using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ViceBladeSync.Configuration;
using Jellyfin.Plugin.ViceBladeSync.PreRoll;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ViceBladeSync.Sync;

/// <summary>
/// Thread-safe coordinator managing active <see cref="SyncGroup"/> rooms, Auto-Sync matching within 60s,
/// manual "Launch Together" barrier starts, 30-minute break-sync snoozes, dropout alerts, and action dispatch.
/// </summary>
public sealed class SyncGroupManager
{
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly PreRollAssetService _preRollAssets;
    private readonly SyncDecisionEngine _engine;
    private readonly ILogger<SyncGroupManager> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<string, SyncGroup> _groupsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _groupIdBySessionId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _snoozedUntilBySessionId = new(StringComparer.Ordinal);

    public SyncGroupManager(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        PreRollAssetService preRollAssets,
        SyncDecisionEngine engine,
        ILogger<SyncGroupManager> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _preRollAssets = preRollAssets;
        _engine = engine;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Determines whether an incoming playback request checked inside <see cref="ViceBladeIntroProvider"/>
    /// will form or join an active sync session (so the 4s cinema pre-roll bumper should play).
    /// </summary>
    public bool WillTriggerOrJoinSyncForIntro(
        Guid itemId,
        string itemName,
        Guid userId,
        string userName,
        DateTimeOffset nowUtc)
    {
        var config = Config;
        if (!config.EnableSync || _preRollAssets.IsPreRollItem(itemId))
        {
            return false;
        }

        var liveSessions = CaptureLiveSnapshots(nowUtc);

        lock (_gate)
        {
            // 1. Existing group for this item
            var existingGroup = _groupsById.Values.FirstOrDefault(g => g.ItemId == itemId);
            if (existingGroup is not null)
            {
                if (!config.AllowSameUserMultiDeviceSync
                    && existingGroup.Participants.Count > 0
                    && existingGroup.Participants.Values.All(p => p.UserId == userId))
                {
                    return false;
                }

                return true;
            }

            if (!config.EnableAutoSyncWithinOneMinute)
            {
                return false;
            }

            var maxWindowTicks = TimeSpan.FromSeconds(Math.Max(5, config.AutoSyncMaxPositionDeltaSeconds)).Ticks;

            // 2. Any active controllable non-snoozed session already playing this item within [0..window]
            foreach (var s in liveSessions)
            {
                if (!s.SupportsMediaControl || s.NowPlayingItemId != itemId || IsSessionSnoozedLocked(s.SessionId, nowUtc))
                {
                    continue;
                }

                if (!config.AllowSameUserMultiDeviceSync && s.UserId == userId)
                {
                    continue;
                }

                var estTicks = EstimateSnapshotPositionTicks(s, nowUtc);
                if (estTicks <= maxWindowTicks)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Called when <see cref="ViceBladeIntroProvider"/> injects the 4s pre-roll bumper for a joining viewer:
    /// holds any already-playing candidate viewer(s) in a brief <see cref="SyncGroupPhase.PreRollWaiting"/> pause
    /// with an informative toast until the joining viewer transitions onto the feature video.
    /// </summary>
    public async Task NotifyIncomingPreRollJoinAsync(
        Guid itemId,
        string itemName,
        string joiningUserName,
        DateTimeOffset nowUtc)
    {
        var config = Config;
        var liveSessions = CaptureLiveSnapshots(nowUtc);
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            var group = _groupsById.Values.FirstOrDefault(g => g.ItemId == itemId);
            if (group is null)
            {
                var maxWindowTicks = TimeSpan.FromSeconds(Math.Max(5, config.AutoSyncMaxPositionDeltaSeconds)).Ticks;
                var activeCandidates = liveSessions
                    .Where(s => s.SupportsMediaControl
                        && s.NowPlayingItemId == itemId
                        && !IsSessionSnoozedLocked(s.SessionId, nowUtc)
                        && EstimateSnapshotPositionTicks(s, nowUtc) <= maxWindowTicks)
                    .ToList();

                if (activeCandidates.Count == 0)
                {
                    return;
                }

                var primary = activeCandidates[0];
                var targetTicks = EstimateSnapshotPositionTicks(primary, nowUtc);
                group = new SyncGroup
                {
                    ItemId = itemId,
                    ItemName = itemName,
                    LeaderSessionId = primary.SessionId,
                    Phase = SyncGroupPhase.PreRollWaiting,
                    BarrierTargetTicks = targetTicks,
                    BarrierStartedUtc = nowUtc,
                    PreRollWaitDeadlineUtc = nowUtc.AddSeconds(12),
                };
                group.SetAnchor(targetTicks, isPaused: true, nowUtc);
                _groupsById[group.GroupId] = group;

                foreach (var c in activeCandidates)
                {
                    var p = CreateParticipant(c, EstimateSnapshotPositionTicks(c, nowUtc), nowUtc);
                    group.Participants[c.SessionId] = p;
                    _groupIdBySessionId[c.SessionId] = group.GroupId;

                    if (!c.IsPaused)
                    {
                        p.LastBarrierCommandUtc = nowUtc;
                        p.Suppression = SyncDecisionEngine.CreateSuppression(true, targetTicks, config, nowUtc);
                        actions.Add(new SyncAction(SyncActionKind.Pause, c.SessionId));
                    }

                    if (config.EnableToastNotifications)
                    {
                        actions.Add(new SyncAction(
                            SyncActionKind.Toast,
                            c.SessionId,
                            ToastHeader: "ViceBladeSync",
                            ToastText: $"{joiningUserName} is joining — aligning playback...",
                            ToastTimeoutMs: 5000));
                    }
                }
            }
            else if (group.Phase == SyncGroupPhase.Synced)
            {
                var targetTicks = group.EstimateGroupPositionTicks(nowUtc);
                group.Phase = SyncGroupPhase.PreRollWaiting;
                group.BarrierTargetTicks = targetTicks;
                group.BarrierStartedUtc = nowUtc;
                group.PreRollWaitDeadlineUtc = nowUtc.AddSeconds(12);
                group.SetAnchor(targetTicks, isPaused: true, nowUtc);

                foreach (var p in group.Participants.Values)
                {
                    p.LastBarrierCommandUtc = nowUtc;
                    p.Suppression = SyncDecisionEngine.CreateSuppression(true, targetTicks, config, nowUtc);
                    actions.Add(new SyncAction(SyncActionKind.Pause, p.SessionId));

                    if (config.EnableToastNotifications)
                    {
                        actions.Add(new SyncAction(
                            SyncActionKind.Toast,
                            p.SessionId,
                            ToastHeader: "ViceBladeSync",
                            ToastText: $"{joiningUserName} is joining — aligning playback...",
                            ToastTimeoutMs: 5000));
                    }
                }
            }
        }

        await DispatchActionsAsync(actions, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles <c>ISessionManager.PlaybackStart</c> and non-automated <c>PlaybackProgress</c> events.
    /// </summary>
    public async Task HandlePlaybackEventAsync(SessionSnapshot report, bool isStartEvent, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var config = Config;
        if (!config.EnableSync || !report.SupportsMediaControl || !report.NowPlayingItemId.HasValue)
        {
            return;
        }

        var itemId = report.NowPlayingItemId.Value;

        // Ignore the 4s pre-roll bumper item itself so it plays cleanly to completion before main barrier sync.
        if (_preRollAssets.IsPreRollItem(itemId))
        {
            return;
        }

        var liveSessions = CaptureLiveSnapshots(nowUtc);
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            PruneExpiredSnoozesLocked(nowUtc);

            if (_groupIdBySessionId.TryGetValue(report.SessionId, out var existingGroupId)
                && _groupsById.TryGetValue(existingGroupId, out var currentGroup))
            {
                if (currentGroup.ItemId != itemId)
                {
                    // Participant switched to a completely different video: detach cleanly from old group first.
                    DetachParticipantLocked(currentGroup, report.SessionId, config, nowUtc, actions, reason: "switched media");
                }
                else
                {
                    currentGroup.PendingLaunchSessionIds.Remove(report.SessionId);
                    if (!currentGroup.Participants.TryGetValue(report.SessionId, out var participant))
                    {
                        participant = CreateParticipant(report, report.PositionTicks ?? currentGroup.BarrierTargetTicks, nowUtc);
                        currentGroup.Participants[report.SessionId] = participant;
                    }

                    _engine.EvaluatePlaybackReport(currentGroup, participant, report, config, nowUtc, actions);
                    goto Dispatch;
                }
            }

            // Check if this session was pending in a "Launch Together" group
            var pendingLaunchGroup = _groupsById.Values.FirstOrDefault(
                g => g.ItemId == itemId && g.PendingLaunchSessionIds.Contains(report.SessionId));
            if (pendingLaunchGroup is not null)
            {
                pendingLaunchGroup.PendingLaunchSessionIds.Remove(report.SessionId);
                var participant = CreateParticipant(report, report.PositionTicks ?? pendingLaunchGroup.BarrierTargetTicks, nowUtc);
                pendingLaunchGroup.Participants[report.SessionId] = participant;
                _groupIdBySessionId[report.SessionId] = pendingLaunchGroup.GroupId;
                _engine.EvaluatePlaybackReport(pendingLaunchGroup, participant, report, config, nowUtc, actions);
                goto Dispatch;
            }

            if (IsSessionSnoozedLocked(report.SessionId, nowUtc))
            {
                return;
            }

            // Auto-Sync discovery (or joining a PreRollWaiting room created seconds earlier by ViceBladeIntroProvider)
            var matchingGroup = _groupsById.Values.FirstOrDefault(g => g.ItemId == itemId);
            if (matchingGroup is not null)
            {
                var sameUserBlocked = !config.AllowSameUserMultiDeviceSync
                    && matchingGroup.Participants.Count > 0
                    && matchingGroup.Participants.Values.All(p => p.UserId == report.UserId);

                if (!sameUserBlocked)
                {
                    var groupPos = matchingGroup.Phase == SyncGroupPhase.Synced
                        ? matchingGroup.EstimateGroupPositionTicks(nowUtc)
                        : matchingGroup.BarrierTargetTicks;
                    var reportPos = report.PositionTicks ?? 0L;
                    var maxWindowTicks = TimeSpan.FromSeconds(Math.Max(5, config.AutoSyncMaxPositionDeltaSeconds)).Ticks;

                    var eligibleToJoin = matchingGroup.Phase == SyncGroupPhase.PreRollWaiting
                        || (config.EnableAutoSyncWithinOneMinute && Math.Abs(reportPos - groupPos) <= maxWindowTicks);

                    if (eligibleToJoin)
                    {
                        var joiner = CreateParticipant(report, reportPos, nowUtc);
                        matchingGroup.Participants[report.SessionId] = joiner;
                        _groupIdBySessionId[report.SessionId] = matchingGroup.GroupId;

                        _logger.LogInformation(
                            "Session {SessionId} ({User} @ {Device}) joined ViceBladeSync group {GroupId} on '{Item}' at {Target}",
                            report.SessionId,
                            report.UserName,
                            report.DeviceName,
                            matchingGroup.GroupId,
                            matchingGroup.ItemName,
                            SyncDecisionEngine.FormatTimestamp(groupPos));

                        _engine.TransitionToBarrier(matchingGroup, groupPos, config, nowUtc, actions, announceToast: true);
                        goto Dispatch;
                    }
                }
            }

            // Check if another standalone active controllable session is playing the same item within the Auto-Sync window
            if (config.EnableAutoSyncWithinOneMinute)
            {
                var reportPos = report.PositionTicks ?? 0L;
                var maxWindowTicks = TimeSpan.FromSeconds(Math.Max(5, config.AutoSyncMaxPositionDeltaSeconds)).Ticks;

                var peer = liveSessions.FirstOrDefault(s =>
                    !string.Equals(s.SessionId, report.SessionId, StringComparison.Ordinal)
                    && s.SupportsMediaControl
                    && s.NowPlayingItemId == itemId
                    && !IsSessionSnoozedLocked(s.SessionId, nowUtc)
                    && !_groupIdBySessionId.ContainsKey(s.SessionId)
                    && (config.AllowSameUserMultiDeviceSync || s.UserId != report.UserId)
                    && Math.Abs(EstimateSnapshotPositionTicks(s, nowUtc) - reportPos) <= maxWindowTicks);

                if (peer is not null)
                {
                    var peerPos = EstimateSnapshotPositionTicks(peer, nowUtc);
                    var targetTicks = Math.Max(peerPos, reportPos);
                    var itemName = report.NowPlayingItemName ?? peer.NowPlayingItemName ?? itemId.ToString();

                    var newGroup = new SyncGroup
                    {
                        ItemId = itemId,
                        ItemName = itemName,
                        LeaderSessionId = peer.SessionId,
                        Phase = SyncGroupPhase.BarrierAligning,
                        BarrierTargetTicks = targetTicks,
                        BarrierStartedUtc = nowUtc,
                    };
                    newGroup.SetAnchor(targetTicks, isPaused: true, nowUtc);

                    var p1 = CreateParticipant(peer, peerPos, nowUtc);
                    var p2 = CreateParticipant(report, reportPos, nowUtc);
                    newGroup.Participants[peer.SessionId] = p1;
                    newGroup.Participants[report.SessionId] = p2;
                    _groupsById[newGroup.GroupId] = newGroup;
                    _groupIdBySessionId[peer.SessionId] = newGroup.GroupId;
                    _groupIdBySessionId[report.SessionId] = newGroup.GroupId;

                    _logger.LogInformation(
                        "Auto-Sync formed ViceBladeSync group {GroupId} for '{Item}' across {User1} ({Device1}) and {User2} ({Device2}) @ {Target}",
                        newGroup.GroupId,
                        itemName,
                        peer.UserName,
                        peer.DeviceName,
                        report.UserName,
                        report.DeviceName,
                        SyncDecisionEngine.FormatTimestamp(targetTicks));

                    _engine.TransitionToBarrier(newGroup, targetTicks, config, nowUtc, actions, announceToast: true);
                }
            }
        }

    Dispatch:
        if (actions.Count > 0)
        {
            await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Handles <c>PlaybackStopped</c> and <c>SessionEnded</c>, detaching only the exiting session while
    /// keeping survivors playing and notifying them via zero-glitch toasts.
    /// </summary>
    public async Task HandlePlaybackStoppedOrEndedAsync(
        string sessionId,
        Guid? stoppedItemId,
        string reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (_preRollAssets.IsPreRollItem(stoppedItemId))
        {
            // Finishing the 4s pre-roll bumper transitions straight into the feature video; do not detach!
            return;
        }

        var config = Config;
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            if (!_groupIdBySessionId.TryGetValue(sessionId, out var groupId)
                || !_groupsById.TryGetValue(groupId, out var group))
            {
                return;
            }

            if (stoppedItemId.HasValue && stoppedItemId.Value != group.ItemId)
            {
                return;
            }

            DetachParticipantLocked(group, sessionId, config, nowUtc, actions, reason);
        }

        if (actions.Count > 0)
        {
            await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Launches synchronized playback of <paramref name="itemId"/> across <paramref name="sessionIds"/>
    /// with optional cinema pre-roll and Barrier Start at <paramref name="startPositionTicks"/>.
    /// </summary>
    public async Task<string> LaunchTogetherAsync(
        Guid itemId,
        IReadOnlyList<string> sessionIds,
        long startPositionTicks,
        CancellationToken cancellationToken)
    {
        var config = Config;
        var nowUtc = DateTimeOffset.UtcNow;
        var item = _libraryManager.GetItemById(itemId);
        var itemName = item?.Name ?? itemId.ToString();

        Guid? prerollId = null;
        if (config.EnablePreRollBumper && _preRollAssets.ShouldPlayPreRoll(itemId, config.PreRollCooldownHours, nowUtc, markShown: false))
        {
            var (pid, _) = await _preRollAssets.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            if (pid.HasValue && _preRollAssets.ShouldPlayPreRoll(itemId, config.PreRollCooldownHours, nowUtc, markShown: true))
            {
                prerollId = pid.Value;
            }
        }

        var liveById = CaptureLiveSnapshots(nowUtc).ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        var validSessions = sessionIds
            .Where(id => liveById.TryGetValue(id, out var s) && s.SupportsMediaControl)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (validSessions.Count == 0)
        {
            throw new InvalidOperationException("No valid remote-controllable sessions selected.");
        }

        var actions = new List<SyncAction>();
        string groupId;

        lock (_gate)
        {
            foreach (var sid in validSessions)
            {
                _snoozedUntilBySessionId.Remove(sid);
                if (_groupIdBySessionId.TryGetValue(sid, out var oldGid) && _groupsById.TryGetValue(oldGid, out var oldGroup))
                {
                    DetachParticipantLocked(oldGroup, sid, config, nowUtc, actions, "starting new Launch Together");
                }
            }

            var group = new SyncGroup
            {
                ItemId = itemId,
                ItemName = itemName,
                LeaderSessionId = validSessions[0],
                Phase = SyncGroupPhase.BarrierAligning,
                BarrierTargetTicks = Math.Max(0L, startPositionTicks),
                BarrierStartedUtc = nowUtc,
            };
            group.SetAnchor(group.BarrierTargetTicks, isPaused: true, nowUtc);
            _groupsById[group.GroupId] = group;
            groupId = group.GroupId;

            var playQueue = prerollId.HasValue
                ? new[] { prerollId.Value, itemId }
                : new[] { itemId };
            var initialPlayTicks = prerollId.HasValue ? 0L : Math.Max(0L, startPositionTicks);

            foreach (var sid in validSessions)
            {
                group.PendingLaunchSessionIds.Add(sid);
                _groupIdBySessionId[sid] = group.GroupId;
                actions.Add(new SyncAction(
                    SyncActionKind.PlayMedia,
                    sid,
                    PlayItemIds: playQueue,
                    PositionTicks: initialPlayTicks));
            }
        }

        await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
        return groupId;
    }

    /// <summary>
    /// Pulls an idle or separate controllable session into an active <see cref="SyncGroup"/>.
    /// </summary>
    public async Task JoinExistingGroupAsync(string groupId, string sessionId, CancellationToken cancellationToken)
    {
        var config = Config;
        var nowUtc = DateTimeOffset.UtcNow;
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            if (!_groupsById.TryGetValue(groupId, out var group))
            {
                throw new KeyNotFoundException($"Sync group '{groupId}' is no longer active.");
            }

            _snoozedUntilBySessionId.Remove(sessionId);
            if (_groupIdBySessionId.TryGetValue(sessionId, out var prevGid) && prevGid != groupId
                && _groupsById.TryGetValue(prevGid, out var prevGroup))
            {
                DetachParticipantLocked(prevGroup, sessionId, config, nowUtc, actions, "switching sync room");
            }

            var targetTicks = group.EstimateGroupPositionTicks(nowUtc);
            group.PendingLaunchSessionIds.Add(sessionId);
            _groupIdBySessionId[sessionId] = group.GroupId;
            _engine.TransitionToBarrier(group, targetTicks, config, nowUtc, actions, announceToast: true);

            actions.Add(new SyncAction(
                SyncActionKind.PlayMedia,
                sessionId,
                PlayItemIds: new[] { group.ItemId },
                PositionTicks: targetTicks));
        }

        await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches <paramref name="sessionId"/> from any active sync group and snoozes Auto-Sync for that session.
    /// </summary>
    public async Task LeaveGroupAndSnoozeAsync(string sessionId, CancellationToken cancellationToken)
    {
        var config = Config;
        var nowUtc = DateTimeOffset.UtcNow;
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            _snoozedUntilBySessionId[sessionId] = nowUtc.AddMinutes(Math.Max(1, config.AutoSyncSnoozeMinutes));
            if (_groupIdBySessionId.TryGetValue(sessionId, out var gid) && _groupsById.TryGetValue(gid, out var group))
            {
                DetachParticipantLocked(group, sessionId, config, nowUtc, actions, "opted out to watch alone");
            }

            if (config.EnableToastNotifications)
            {
                actions.Add(new SyncAction(
                    SyncActionKind.Toast,
                    sessionId,
                    ToastHeader: "ViceBladeSync",
                    ToastText: $"Sync disabled for this device ({config.AutoSyncSnoozeMinutes}m snooze).",
                    ToastTimeoutMs: 4000));
            }
        }

        await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Clears any active Auto-Sync snooze on <paramref name="sessionId"/>.
    /// </summary>
    public void ClearSnooze(string sessionId)
    {
        lock (_gate)
        {
            _snoozedUntilBySessionId.Remove(sessionId);
        }
    }

    /// <summary>
    /// Periodic 1-second watchdog tick enforcing barrier timeouts and detecting silent WebSocket/iOS dropouts.
    /// </summary>
    public async Task RunWatchdogTickAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var config = Config;
        if (!config.EnableSync)
        {
            return;
        }

        var liveById = CaptureLiveSnapshots(nowUtc).ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        var actions = new List<SyncAction>();

        lock (_gate)
        {
            PruneExpiredSnoozesLocked(nowUtc);

            foreach (var group in _groupsById.Values.ToList())
            {
                // Detect silent client disconnects (e.g. iOS background drop or dead socket > 35s stale)
                foreach (var participant in group.Participants.Values.ToList())
                {
                    if (!liveById.TryGetValue(participant.SessionId, out var live))
                    {
                        DetachParticipantLocked(group, participant.SessionId, config, nowUtc, actions, "disconnected");
                        continue;
                    }

                    participant.LastSessionCheckInUtc = live.LastPlaybackCheckInUtc;
                    var staleDuration = nowUtc - live.LastPlaybackCheckInUtc;

                    if (!group.GroupIsPaused && staleDuration > TimeSpan.FromSeconds(45))
                    {
                        DetachParticipantLocked(group, participant.SessionId, config, nowUtc, actions, "connection timed out");
                        continue;
                    }

                    if (live.NowPlayingItemId is null && (nowUtc - participant.LastReportUtc) > TimeSpan.FromSeconds(6))
                    {
                        DetachParticipantLocked(group, participant.SessionId, config, nowUtc, actions, "stopped playback");
                    }
                }

                if (!_groupsById.ContainsKey(group.GroupId))
                {
                    continue;
                }

                var keepAlive = _engine.EvaluateWatchdogTick(group, config, nowUtc, actions);
                if (!keepAlive)
                {
                    DissolveGroupLocked(group);
                }
            }
        }

        if (actions.Count > 0)
        {
            await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a JSON-serializable status snapshot for the Admin config page and Quick-Sync portal.
    /// </summary>
    public object GetStatusDto(DateTimeOffset nowUtc)
    {
        var config = Config;
        var liveSessions = CaptureLiveSnapshots(nowUtc);

        lock (_gate)
        {
            PruneExpiredSnoozesLocked(nowUtc);

            var groupsDto = _groupsById.Values.Select(g => new
            {
                groupId = g.GroupId,
                itemId = g.ItemId,
                itemName = g.ItemName,
                phase = g.Phase.ToString(),
                isPaused = g.GroupIsPaused,
                estimatedPositionTicks = g.EstimateGroupPositionTicks(nowUtc),
                leaderSessionId = g.LeaderSessionId,
                participants = g.Participants.Values.Select(p => new
                {
                    sessionId = p.SessionId,
                    userId = p.UserId,
                    userName = p.UserName,
                    client = p.ClientName,
                    deviceName = p.DeviceName,
                    isPaused = p.IsPaused,
                    estimatedPositionTicks = p.EstimatePositionTicks(nowUtc),
                }).ToList(),
            }).ToList();

            var sessionsDto = liveSessions
                .Where(s => s.SupportsMediaControl)
                .Select(s => new
                {
                    sessionId = s.SessionId,
                    userId = s.UserId,
                    userName = s.UserName,
                    client = s.ClientName,
                    deviceName = s.DeviceName,
                    deviceId = s.DeviceId,
                    nowPlayingItemId = s.NowPlayingItemId,
                    nowPlayingItemName = s.NowPlayingItemName,
                    positionTicks = EstimateSnapshotPositionTicks(s, nowUtc),
                    isPaused = s.IsPaused,
                    isSnoozed = IsSessionSnoozedLocked(s.SessionId, nowUtc),
                    activeGroupId = _groupIdBySessionId.TryGetValue(s.SessionId, out var gid) ? gid : null,
                }).ToList();

            return new
            {
                syncEnabled = config.EnableSync,
                autoSyncEnabled = config.EnableAutoSyncWithinOneMinute,
                autoSyncWindowSeconds = config.AutoSyncMaxPositionDeltaSeconds,
                anyoneCanControl = config.AnyoneCanControlPlayback,
                allowSameUserMultiDevice = config.AllowSameUserMultiDeviceSync,
                activeGroups = groupsDto,
                controllableSessions = sessionsDto,
            };
        }
    }

    public static SessionSnapshot? ToSnapshot(SessionInfo? session, long? overridePositionTicks = null, bool? overridePaused = null)
    {
        if (session is null || string.IsNullOrEmpty(session.Id))
        {
            return null;
        }

        var checkIn = session.LastPlaybackCheckIn > DateTime.MinValue
            ? new DateTimeOffset(DateTime.SpecifyKind(session.LastPlaybackCheckIn, DateTimeKind.Utc))
            : new DateTimeOffset(DateTime.SpecifyKind(session.LastActivityDate, DateTimeKind.Utc));

        var itemId = session.NowPlayingItem?.Id ?? session.FullNowPlayingItem?.Id;
        var itemName = session.NowPlayingItem?.Name ?? session.FullNowPlayingItem?.Name;
        var posTicks = overridePositionTicks ?? session.PlayState?.PositionTicks;
        var isPaused = overridePaused ?? session.PlayState?.IsPaused ?? false;

        return new SessionSnapshot(
            SessionId: session.Id,
            UserId: session.UserId,
            UserName: session.UserName ?? "Viewer",
            ClientName: session.Client ?? "Jellyfin Client",
            DeviceName: session.DeviceName ?? "Device",
            DeviceId: session.DeviceId ?? string.Empty,
            SupportsMediaControl: session.SupportsMediaControl,
            NowPlayingItemId: itemId,
            NowPlayingItemName: itemName,
            PositionTicks: posTicks,
            IsPaused: isPaused,
            LastPlaybackCheckInUtc: checkIn);
    }

    private static ParticipantState CreateParticipant(SessionSnapshot snapshot, long initialTicks, DateTimeOffset nowUtc)
    {
        return new ParticipantState
        {
            SessionId = snapshot.SessionId,
            UserId = snapshot.UserId,
            UserName = snapshot.UserName,
            ClientName = snapshot.ClientName,
            DeviceName = snapshot.DeviceName,
            DeviceId = snapshot.DeviceId,
            LastReportedPositionTicks = Math.Max(0L, initialTicks),
            LastReportUtc = nowUtc,
            LastSessionCheckInUtc = snapshot.LastPlaybackCheckInUtc,
            IsPaused = snapshot.IsPaused,
        };
    }

    private static long EstimateSnapshotPositionTicks(SessionSnapshot snapshot, DateTimeOffset nowUtc)
    {
        if (!snapshot.NowPlayingItemId.HasValue)
        {
            return 0L;
        }

        var baseTicks = Math.Max(0L, snapshot.PositionTicks ?? 0L);
        if (snapshot.IsPaused)
        {
            return baseTicks;
        }

        var elapsed = nowUtc - snapshot.LastPlaybackCheckInUtc;
        if (elapsed <= TimeSpan.Zero)
        {
            return baseTicks;
        }

        var capped = Math.Min(elapsed.Ticks, TimeSpan.FromSeconds(15).Ticks);
        return baseTicks + capped;
    }

    private List<SessionSnapshot> CaptureLiveSnapshots(DateTimeOffset nowUtc)
    {
        var list = new List<SessionSnapshot>();
        foreach (var s in _sessionManager.Sessions)
        {
            if (!s.IsActive)
            {
                continue;
            }

            var snap = ToSnapshot(s);
            if (snap is not null)
            {
                list.Add(snap);
            }
        }

        return list;
    }

    private void DetachParticipantLocked(
        SyncGroup group,
        string sessionId,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions,
        string reason)
    {
        group.PendingLaunchSessionIds.Remove(sessionId);
        _groupIdBySessionId.Remove(sessionId);

        if (!group.Participants.Remove(sessionId, out var removed))
        {
            if (group.Participants.Count == 0 && group.PendingLaunchSessionIds.Count == 0)
            {
                DissolveGroupLocked(group);
            }

            return;
        }

        _logger.LogInformation(
            "Detached {User} ({Device}, {SessionId}) from ViceBladeSync group {GroupId}: {Reason}",
            removed.UserName,
            removed.DeviceName,
            sessionId,
            group.GroupId,
            reason);

        // Seamless leader handoff if the initial leader disconnected
        if (string.Equals(group.LeaderSessionId, sessionId, StringComparison.Ordinal) && group.Participants.Count > 0)
        {
            group.LeaderSessionId = group.Participants.Keys.First();
        }

        // Notify remaining viewers via zero-glitch SendMessageCommand toast (double-pulsed on Android TV)
        if (config.EnableToastNotifications)
        {
            foreach (var survivor in group.Participants.Values)
            {
                actions.Add(new SyncAction(
                    SyncActionKind.Toast,
                    survivor.SessionId,
                    ToastHeader: "ViceBladeSync",
                    ToastText: $"{removed.UserName} ({removed.DeviceName}) left sync ({reason}) — continuing playback.",
                    ToastTimeoutMs: 5500,
                    DoublePulseToast: config.DoublePulseAndroidTvToasts && survivor.IsAndroidTv));
            }
        }

        // If <= 1 participant remains (and no pending launches), release any barrier hold and dissolve the group
        if (group.Participants.Count <= 1 && group.PendingLaunchSessionIds.Count == 0)
        {
            if (group.Phase != SyncGroupPhase.Synced)
            {
                foreach (var survivor in group.Participants.Values)
                {
                    survivor.IsPaused = false;
                    survivor.Suppression = SyncDecisionEngine.CreateSuppression(false, null, config, nowUtc);
                    actions.Add(new SyncAction(SyncActionKind.Unpause, survivor.SessionId));
                }
            }

            DissolveGroupLocked(group);
        }
        else if (group.Phase == SyncGroupPhase.BarrierAligning)
        {
            // Check if the remaining participants were already BarrierReady (the detached device was the last blocker!)
            _engine.EvaluateWatchdogTick(group, config, nowUtc, actions);
        }
    }

    private void DissolveGroupLocked(SyncGroup group)
    {
        foreach (var sid in group.Participants.Keys)
        {
            _groupIdBySessionId.Remove(sid);
        }

        foreach (var sid in group.PendingLaunchSessionIds)
        {
            _groupIdBySessionId.Remove(sid);
        }

        _groupsById.Remove(group.GroupId);
    }

    private bool IsSessionSnoozedLocked(string sessionId, DateTimeOffset nowUtc)
    {
        return _snoozedUntilBySessionId.TryGetValue(sessionId, out var until) && nowUtc < until;
    }

    private void PruneExpiredSnoozesLocked(DateTimeOffset nowUtc)
    {
        foreach (var kvp in _snoozedUntilBySessionId.ToList())
        {
            if (nowUtc >= kvp.Value)
            {
                _snoozedUntilBySessionId.Remove(kvp.Key);
            }
        }
    }

    private async Task DispatchActionsAsync(List<SyncAction> actions, CancellationToken cancellationToken)
    {
        foreach (var action in actions)
        {
            if (action.DelayMs > 0)
            {
                var delayed = action with { DelayMs = 0 };
                _ = Task.Run(
                    async () =>
                    {
                        await Task.Delay(action.DelayMs, CancellationToken.None).ConfigureAwait(false);
                        await ExecuteSingleActionAsync(delayed, CancellationToken.None).ConfigureAwait(false);
                    },
                    CancellationToken.None);
            }
            else
            {
                await ExecuteSingleActionAsync(action, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteSingleActionAsync(SyncAction action, CancellationToken cancellationToken)
    {
        try
        {
            switch (action.Kind)
            {
                case SyncActionKind.PlayMedia:
                    if (action.PlayItemIds is { Length: > 0 })
                    {
                        await _sessionManager.SendPlayCommand(
                            string.Empty,
                            action.TargetSessionId,
                            new PlayRequest
                            {
                                ItemIds = action.PlayItemIds,
                                StartPositionTicks = action.PositionTicks,
                                PlayCommand = PlayCommand.PlayNow,
                            },
                            cancellationToken).ConfigureAwait(false);
                    }

                    break;

                case SyncActionKind.Pause:
                    await _sessionManager.SendPlaystateCommand(
                        string.Empty,
                        action.TargetSessionId,
                        new PlaystateRequest { Command = PlaystateCommand.Pause },
                        cancellationToken).ConfigureAwait(false);
                    break;

                case SyncActionKind.Unpause:
                    await _sessionManager.SendPlaystateCommand(
                        string.Empty,
                        action.TargetSessionId,
                        new PlaystateRequest { Command = PlaystateCommand.Unpause },
                        cancellationToken).ConfigureAwait(false);
                    break;

                case SyncActionKind.Seek:
                    await _sessionManager.SendPlaystateCommand(
                        string.Empty,
                        action.TargetSessionId,
                        new PlaystateRequest
                        {
                            Command = PlaystateCommand.Seek,
                            SeekPositionTicks = Math.Max(0L, action.PositionTicks ?? 0L),
                        },
                        cancellationToken).ConfigureAwait(false);
                    break;

                case SyncActionKind.Toast:
                    var msg = new MessageCommand
                    {
                        Header = action.ToastHeader ?? "ViceBladeSync",
                        Text = action.ToastText ?? string.Empty,
                        TimeoutMs = action.ToastTimeoutMs,
                    };
                    await _sessionManager.SendMessageCommand(
                        string.Empty,
                        action.TargetSessionId,
                        msg,
                        cancellationToken).ConfigureAwait(false);

                    if (action.DoublePulseToast)
                    {
                        _ = Task.Run(
                            async () =>
                            {
                                try
                                {
                                    await Task.Delay(3500, CancellationToken.None).ConfigureAwait(false);
                                    await _sessionManager.SendMessageCommand(
                                        string.Empty,
                                        action.TargetSessionId,
                                        msg,
                                        CancellationToken.None).ConfigureAwait(false);
                                }
                                catch
                                {
                                    // Best-effort second pulse
                                }
                            },
                            CancellationToken.None);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to dispatch ViceBladeSync {ActionKind} command to session {SessionId}",
                action.Kind,
                action.TargetSessionId);
        }
    }
}
