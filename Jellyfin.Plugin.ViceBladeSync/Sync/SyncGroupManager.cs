using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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
    /// <summary>
    /// Grace window allowing a client (or bridged split WebOS session) to briefly reconnect its WebSocket
    /// before being detached from an active sync room.
    /// </summary>
    public static readonly TimeSpan LostRemoteControlGracePeriod = TimeSpan.FromSeconds(10);

    private readonly ISessionManager? _sessionManager;
    private readonly ILibraryManager? _libraryManager;
    private readonly PreRollAssetService? _preRollAssets;
    private readonly SyncDecisionEngine _engine;
    private readonly ILogger<SyncGroupManager> _logger;
    private readonly Func<IReadOnlyList<RawSessionDescriptor>>? _testRawSessionsProvider;
    private readonly Func<SyncAction, string, CancellationToken, Task>? _testActionExecutor;
    private readonly Func<PluginConfiguration>? _testConfigProvider;

    private readonly object _gate = new();
    private readonly Dictionary<string, SyncGroup> _groupsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _groupIdBySessionId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _snoozedUntilBySessionId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _commandSessionIdBySessionId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedBridgedPairKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedUncontrollableSessionIds = new(StringComparer.Ordinal);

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

    private SyncGroupManager(
        Func<IReadOnlyList<RawSessionDescriptor>> rawSessionsProvider,
        Func<SyncAction, string, CancellationToken, Task> actionExecutor,
        Func<PluginConfiguration> configProvider,
        SyncDecisionEngine engine,
        ILogger<SyncGroupManager> logger)
    {
        _testRawSessionsProvider = rawSessionsProvider;
        _testActionExecutor = actionExecutor;
        _testConfigProvider = configProvider;
        _engine = engine;
        _logger = logger;
    }

    internal static SyncGroupManager CreateForTesting(
        Func<IReadOnlyList<RawSessionDescriptor>> rawSessionsProvider,
        Func<SyncAction, string, CancellationToken, Task> actionExecutor,
        Func<PluginConfiguration> configProvider,
        SyncDecisionEngine engine,
        ILogger<SyncGroupManager> logger) =>
        new(rawSessionsProvider, actionExecutor, configProvider, engine, logger);

    private PluginConfiguration Config =>
        _testConfigProvider is not null ? _testConfigProvider() : GetHostConfig();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginConfiguration GetHostConfig() =>
        Plugin.Instance?.Configuration ?? new PluginConfiguration();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? TryResolveLibraryItemName(Guid itemId) =>
        _libraryManager?.GetItemById(itemId)?.Name;

    private bool IsPreRoll(Guid? itemId) =>
        _preRollAssets is not null && IsPreRollCore(itemId);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsPreRollCore(Guid? itemId) =>
        _preRollAssets!.IsPreRollItem(itemId);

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
        if (!config.EnableSync || IsPreRoll(itemId))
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
        if (!config.EnableSync || !report.NowPlayingItemId.HasValue)
        {
            return;
        }

        var itemId = report.NowPlayingItemId.Value;

        // Ignore the 4s pre-roll bumper item itself so it plays cleanly to completion before main barrier sync.
        if (IsPreRoll(itemId))
        {
            return;
        }

        // Resolve live sessions BEFORE checking SupportsMediaControl so split HTTP/WebSocket sessions
        // (such as Jellyfin for WebOS / Jellyfin Web) inherit their paired WebSocket transport!
        var liveSessions = CaptureLiveSnapshots(nowUtc);
        var resolvedReport = liveSessions.FirstOrDefault(s => string.Equals(s.SessionId, report.SessionId, StringComparison.Ordinal));
        if (resolvedReport is not null)
        {
            report = report with
            {
                SupportsMediaControl = report.SupportsMediaControl || resolvedReport.SupportsMediaControl,
                CommandSessionId = resolvedReport.CommandSessionId ?? report.CommandSessionId,
                IsBridgedSession = resolvedReport.IsBridgedSession,
                TransportClientName = resolvedReport.TransportClientName,
            };
        }

        if (!report.SupportsMediaControl)
        {
            return;
        }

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

                    participant.IsBridgedSession = report.IsBridgedSession;
                    participant.TransportClientName = report.TransportClientName;
                    participant.LostControlSinceUtc = null;
                    _engine.EvaluatePlaybackReport(currentGroup, participant, report, config, nowUtc, actions);
                    PruneStaleGroupSessionMappingsLocked(currentGroup);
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
                PruneStaleGroupSessionMappingsLocked(pendingLaunchGroup);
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
                            "Session {SessionId} ({User} @ {Device} [{Tag}]) joined ViceBladeSync group {GroupId} on '{Item}' at {Target}",
                            report.SessionId,
                            report.UserName,
                            report.DeviceName,
                            joiner.ShortSessionTag,
                            matchingGroup.GroupId,
                            matchingGroup.ItemName,
                            SyncDecisionEngine.FormatTimestamp(groupPos));

                        _engine.TransitionToBarrier(matchingGroup, groupPos, config, nowUtc, actions, announceToast: true);
                        goto Dispatch;
                    }
                }
            }

            // Check if one or more standalone active controllable sessions are playing the same item within the Auto-Sync window
            if (config.EnableAutoSyncWithinOneMinute)
            {
                var reportPos = report.PositionTicks ?? 0L;
                var maxWindowTicks = TimeSpan.FromSeconds(Math.Max(5, config.AutoSyncMaxPositionDeltaSeconds)).Ticks;

                var peers = liveSessions.Where(s =>
                    !string.Equals(s.SessionId, report.SessionId, StringComparison.Ordinal)
                    && s.SupportsMediaControl
                    && s.NowPlayingItemId == itemId
                    && !IsSessionSnoozedLocked(s.SessionId, nowUtc)
                    && !_groupIdBySessionId.ContainsKey(s.SessionId)
                    && (config.AllowSameUserMultiDeviceSync || s.UserId != report.UserId)
                    && Math.Abs(EstimateSnapshotPositionTicks(s, nowUtc) - reportPos) <= maxWindowTicks)
                    .ToList();

                if (peers.Count > 0)
                {
                    var primaryPeer = peers[0];
                    var targetTicks = Math.Max(reportPos, peers.Max(p => EstimateSnapshotPositionTicks(p, nowUtc)));
                    var itemName = report.NowPlayingItemName ?? primaryPeer.NowPlayingItemName ?? itemId.ToString();

                    var newGroup = new SyncGroup
                    {
                        ItemId = itemId,
                        ItemName = itemName,
                        LeaderSessionId = primaryPeer.SessionId,
                        Phase = SyncGroupPhase.BarrierAligning,
                        BarrierTargetTicks = targetTicks,
                        BarrierStartedUtc = nowUtc,
                    };
                    newGroup.SetAnchor(targetTicks, isPaused: true, nowUtc);

                    foreach (var peer in peers)
                    {
                        var peerPos = EstimateSnapshotPositionTicks(peer, nowUtc);
                        newGroup.Participants[peer.SessionId] = CreateParticipant(peer, peerPos, nowUtc);
                        _groupIdBySessionId[peer.SessionId] = newGroup.GroupId;
                    }

                    newGroup.Participants[report.SessionId] = CreateParticipant(report, reportPos, nowUtc);
                    _groupIdBySessionId[report.SessionId] = newGroup.GroupId;
                    _groupsById[newGroup.GroupId] = newGroup;

                    var memberDesc = string.Join(
                        ", ",
                        newGroup.Participants.Values.Select(p => $"{p.UserName} ({p.DeviceName} [{p.ShortSessionTag}])"));

                    _logger.LogInformation(
                        "Auto-Sync formed ViceBladeSync group {GroupId} for '{Item}' across {Members} @ {Target}",
                        newGroup.GroupId,
                        itemName,
                        memberDesc,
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
        if (IsPreRoll(stoppedItemId))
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
        var itemName = (_libraryManager is not null ? TryResolveLibraryItemName(itemId) : null) ?? itemId.ToString();

        Guid? prerollId = _preRollAssets is not null && config.EnablePreRollBumper
            ? await TryPreparePreRollForLaunchAsync(itemId, config.PreRollCooldownHours, nowUtc, cancellationToken).ConfigureAwait(false)
            : null;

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
        var liveSessions = CaptureLiveSnapshots(nowUtc);
        var liveTarget = liveSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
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
            _groupIdBySessionId[sessionId] = group.GroupId;

            if (liveTarget is not null && liveTarget.NowPlayingItemId == group.ItemId)
            {
                // Already playing the same item: join directly and align via Barrier Start without restarting playback!
                group.PendingLaunchSessionIds.Remove(sessionId);
                group.Participants[sessionId] = CreateParticipant(
                    liveTarget,
                    EstimateSnapshotPositionTicks(liveTarget, nowUtc),
                    nowUtc);
                _engine.TransitionToBarrier(group, targetTicks, config, nowUtc, actions, announceToast: true);
            }
            else
            {
                group.PendingLaunchSessionIds.Add(sessionId);
                _engine.TransitionToBarrier(group, targetTicks, config, nowUtc, actions, announceToast: true);

                actions.Add(new SyncAction(
                    SyncActionKind.PlayMedia,
                    sessionId,
                    PlayItemIds: new[] { group.ItemId },
                    PositionTicks: targetTicks));
            }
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
    /// Applies a room-wide operator transport command (Pause, Resume, Seek, or Barrier Re-Sync) across all
    /// participants in <paramref name="groupId"/>.
    /// </summary>
    public Task<long> ControlGroupAsync(
        string groupId,
        GroupControlCommand command,
        long? positionTicks,
        long? deltaTicks,
        CancellationToken cancellationToken) =>
        ControlGroupAtAsync(groupId, command, positionTicks, deltaTicks, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<long> ControlGroupAtAsync(
        string groupId,
        GroupControlCommand command,
        long? positionTicks,
        long? deltaTicks,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var config = Config;
        var actions = new List<SyncAction>();
        long targetTicks;
        string itemName;

        lock (_gate)
        {
            if (!_groupsById.TryGetValue(groupId, out var group))
            {
                throw new KeyNotFoundException($"Sync group '{groupId}' is no longer active.");
            }

            itemName = group.ItemName;
            targetTicks = _engine.ApplyOperatorControl(
                group,
                command,
                positionTicks,
                deltaTicks,
                config,
                nowUtc,
                actions);

            PruneStaleGroupSessionMappingsLocked(group);
        }

        _logger.LogInformation(
            "ViceBladeSync room {GroupId} ('{Item}') operator command {Command} -> {Target}",
            groupId,
            itemName,
            command,
            SyncDecisionEngine.FormatTimestamp(targetTicks));

        if (actions.Count > 0)
        {
            await DispatchActionsAsync(actions, cancellationToken).ConfigureAwait(false);
        }

        return targetTicks;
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
                // Detect silent client disconnects (e.g. iOS background drop, WebOS WebSocket loss, or > 45s stale)
                foreach (var participant in group.Participants.Values.ToList())
                {
                    if (!liveById.TryGetValue(participant.SessionId, out var live))
                    {
                        DetachParticipantLocked(group, participant.SessionId, config, nowUtc, actions, "disconnected");
                        continue;
                    }

                    participant.LastSessionCheckInUtc = live.LastPlaybackCheckInUtc;

                    if (!live.SupportsMediaControl)
                    {
                        // Direct or bridged WebSocket transport dropped while HTTP playback session lingered.
                        // Allow a brief reconnect grace window before detaching (works even while room is paused).
                        participant.LostControlSinceUtc ??= nowUtc;
                        if ((nowUtc - participant.LostControlSinceUtc.Value) >= LostRemoteControlGracePeriod)
                        {
                            DetachParticipantLocked(group, participant.SessionId, config, nowUtc, actions, "remote control disconnected");
                            continue;
                        }
                    }
                    else
                    {
                        participant.LostControlSinceUtc = null;
                        participant.IsBridgedSession = live.IsBridgedSession;
                        participant.TransportClientName = live.TransportClientName;
                    }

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
                else
                {
                    PruneStaleGroupSessionMappingsLocked(group);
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

            var groupsDto = _groupsById.Values.Select(g =>
            {
                var groupEstTicks = g.EstimateGroupPositionTicks(nowUtc);
                return new
                {
                    groupId = g.GroupId,
                    itemId = g.ItemId,
                    itemName = g.ItemName,
                    phase = g.Phase.ToString(),
                    isPaused = g.GroupIsPaused,
                    estimatedPositionTicks = groupEstTicks,
                    leaderSessionId = g.LeaderSessionId,
                    participants = g.Participants.Values.Select(p =>
                    {
                        var pEstTicks = p.EstimatePositionTicks(nowUtc);
                        return new
                        {
                            sessionId = p.SessionId,
                            userId = p.UserId,
                            userName = p.UserName,
                            client = p.ClientName,
                            deviceName = p.DeviceName,
                            isPaused = p.IsPaused,
                            isLeader = string.Equals(p.SessionId, g.LeaderSessionId, StringComparison.Ordinal),
                            isBridgedSession = p.IsBridgedSession,
                            transportClient = p.TransportClientName,
                            estimatedPositionTicks = pEstTicks,
                            driftSeconds = Math.Round((pEstTicks - groupEstTicks) / (double)TimeSpan.TicksPerSecond, 2),
                        };
                    }).ToList(),
                };
            }).ToList();

            var sessionsDto = liveSessions
                .Where(s => s.SupportsMediaControl)
                .Select(s => new
                {
                    sessionId = s.SessionId,
                    commandSessionId = s.EffectiveCommandSessionId,
                    isBridgedSession = s.IsBridgedSession,
                    transportClient = s.TransportClientName,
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

            var uncontrollablePlayingDto = liveSessions
                .Where(s => !s.SupportsMediaControl && s.NowPlayingItemId.HasValue)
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
                    reason = s.UncontrollableReason ?? "Not remote-controllable",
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
                uncontrollablePlayingSessions = uncontrollablePlayingDto,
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
            IsBridgedSession = snapshot.IsBridgedSession,
            TransportClientName = snapshot.TransportClientName,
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<Guid?> TryPreparePreRollForLaunchAsync(
        Guid itemId,
        int cooldownHours,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (_preRollAssets is null || !_preRollAssets.ShouldPlayPreRoll(itemId, cooldownHours, nowUtc, markShown: false))
        {
            return null;
        }

        var (pid, _) = await _preRollAssets.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return pid.HasValue && _preRollAssets.ShouldPlayPreRoll(itemId, cooldownHours, nowUtc, markShown: true)
            ? pid.Value
            : null;
    }

    private List<SessionSnapshot> CaptureLiveSnapshots(DateTimeOffset nowUtc)
    {
        var raw = _testRawSessionsProvider is not null
            ? _testRawSessionsProvider().ToList()
            : ReadRawSessionsFromHost();

        var resolved = SessionResolver.Resolve(raw, nowUtc);
        var newlyBridged = new List<BridgedSessionPair>();
        var newlyUncontrollable = new List<SessionSnapshot>();

        lock (_gate)
        {
            _commandSessionIdBySessionId.Clear();
            foreach (var kvp in resolved.CommandSessionIdBySessionId)
            {
                _commandSessionIdBySessionId[kvp.Key] = kvp.Value;
            }

            foreach (var pair in resolved.BridgedPairs)
            {
                var key = $"{pair.PlaybackSessionId}->{pair.CommandSessionId}";
                if (_loggedBridgedPairKeys.Add(key))
                {
                    newlyBridged.Add(pair);
                }
            }

            foreach (var s in resolved.LiveSessions)
            {
                if (s.SupportsMediaControl)
                {
                    _loggedUncontrollableSessionIds.Remove(s.SessionId);
                }
                else if (s.NowPlayingItemId.HasValue && _loggedUncontrollableSessionIds.Add(s.SessionId))
                {
                    newlyUncontrollable.Add(s);
                }
            }
        }

        foreach (var pair in newlyBridged)
        {
            _logger.LogInformation(
                "ViceBladeSync bridged split session {PlaybackSessionId} ({User} @ {Device}, {PlaybackClient}) -> WebSocket transport {CommandSessionId} ({TransportClient})",
                pair.PlaybackSessionId,
                pair.UserName,
                pair.DeviceName,
                pair.PlaybackClientName,
                pair.CommandSessionId,
                pair.TransportClientName);
        }

        foreach (var s in newlyUncontrollable)
        {
            _logger.LogInformation(
                "ViceBladeSync saw playing session {SessionId} ({User} @ {Device}, {Client}) on '{Item}' without remote control: {Reason}",
                s.SessionId,
                s.UserName,
                s.DeviceName,
                s.ClientName,
                s.NowPlayingItemName ?? s.NowPlayingItemId?.ToString(),
                s.UncontrollableReason ?? "Not controllable");
        }

        return resolved.LiveSessions.ToList();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private List<RawSessionDescriptor> ReadRawSessionsFromHost()
    {
        var raw = new List<RawSessionDescriptor>();
        if (_sessionManager is null)
        {
            return raw;
        }

        foreach (var s in _sessionManager.Sessions)
        {
            var desc = SessionResolver.FromSessionInfo(s);
            if (desc is not null)
            {
                raw.Add(desc);
            }
        }

        return raw;
    }

    private string ResolveCommandSessionId(string sessionId)
    {
        if (_sessionManager is null)
        {
            lock (_gate)
            {
                if (_commandSessionIdBySessionId.TryGetValue(sessionId, out var testMapped) && !string.IsNullOrEmpty(testMapped))
                {
                    return testMapped;
                }
            }

            var testLive = CaptureLiveSnapshots(DateTimeOffset.UtcNow);
            var testMatch = testLive.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            return testMatch?.EffectiveCommandSessionId ?? sessionId;
        }

        return ResolveCommandSessionIdFromHost(sessionId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ResolveCommandSessionIdFromHost(string sessionId)
    {
        var sessions = _sessionManager!.Sessions.ToList();

        // If this session itself currently owns an active WebSocket controller, target it directly.
        var direct = sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (direct is not null && direct.SessionControllers.Any(c => c is not null && c.IsSessionActive && c.SupportsMediaControl))
        {
            return sessionId;
        }

        string? cachedMapped = null;
        lock (_gate)
        {
            _commandSessionIdBySessionId.TryGetValue(sessionId, out cachedMapped);
        }

        if (!string.IsNullOrEmpty(cachedMapped))
        {
            var mappedSession = sessions.FirstOrDefault(s => string.Equals(s.Id, cachedMapped, StringComparison.Ordinal));
            if (mappedSession is not null
                && mappedSession.SessionControllers.Any(c => c is not null && c.IsSessionActive && c.SupportsMediaControl))
            {
                return cachedMapped;
            }
        }

        var live = CaptureLiveSnapshots(DateTimeOffset.UtcNow);
        var match = live.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
        return match?.EffectiveCommandSessionId ?? sessionId;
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

    private void PruneStaleGroupSessionMappingsLocked(SyncGroup group)
    {
        List<string>? staleIds = null;
        foreach (var kvp in _groupIdBySessionId)
        {
            if (string.Equals(kvp.Value, group.GroupId, StringComparison.Ordinal)
                && !group.Participants.ContainsKey(kvp.Key)
                && !group.PendingLaunchSessionIds.Contains(kvp.Key))
            {
                staleIds ??= new List<string>();
                staleIds.Add(kvp.Key);
            }
        }

        if (staleIds is not null)
        {
            foreach (var sid in staleIds)
            {
                _groupIdBySessionId.Remove(sid);
            }
        }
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
        var commandSessionId = ResolveCommandSessionId(action.TargetSessionId);
        if (_testActionExecutor is not null)
        {
            await _testActionExecutor(action, commandSessionId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_sessionManager is null)
        {
            return;
        }

        await ExecuteActionViaHostAsync(action, commandSessionId, cancellationToken).ConfigureAwait(false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task ExecuteActionViaHostAsync(SyncAction action, string commandSessionId, CancellationToken cancellationToken)
    {
        try
        {
            switch (action.Kind)
            {
                case SyncActionKind.PlayMedia:
                    if (action.PlayItemIds is { Length: > 0 })
                    {
                        await _sessionManager!.SendPlayCommand(
                            string.Empty,
                            commandSessionId,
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
                    await _sessionManager!.SendPlaystateCommand(
                        string.Empty,
                        commandSessionId,
                        new PlaystateRequest { Command = PlaystateCommand.Pause },
                        cancellationToken).ConfigureAwait(false);
                    break;

                case SyncActionKind.Unpause:
                    await _sessionManager!.SendPlaystateCommand(
                        string.Empty,
                        commandSessionId,
                        new PlaystateRequest { Command = PlaystateCommand.Unpause },
                        cancellationToken).ConfigureAwait(false);
                    break;

                case SyncActionKind.Seek:
                    await _sessionManager!.SendPlaystateCommand(
                        string.Empty,
                        commandSessionId,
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
                    await _sessionManager!.SendMessageCommand(
                        string.Empty,
                        commandSessionId,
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
                                    var retryTargetId = ResolveCommandSessionId(action.TargetSessionId);
                                    await _sessionManager!.SendMessageCommand(
                                        string.Empty,
                                        retryTargetId,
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
                "Failed to dispatch ViceBladeSync {ActionKind} command to session {SessionId} (transport {CommandSessionId})",
                action.Kind,
                action.TargetSessionId,
                commandSessionId);
        }
    }
}
