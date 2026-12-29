using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.ViceBladeSync.Configuration;

namespace Jellyfin.Plugin.ViceBladeSync.Sync;

/// <summary>
/// Deterministic, clock-injected synchronization state machine implementing:
/// - Barrier Start alignment (preserving resume positions &amp; handling I-frame snapping)
/// - Shared Pause/Unpause/Seek mirroring with Local-Jump vs. Buffer-Stall classification
/// - Wide-drift corrective seeks with per-session cooldowns (preventing Seek Death Spirals)
/// - Command Suppression Windows absorbing stale in-flight ticks and keyframe snaps
/// </summary>
public sealed class SyncDecisionEngine
{
    /// <summary>
    /// Tight initial barrier alignment tolerance before the first seek attempt (1.0 second).
    /// </summary>
    public static readonly long InitialBarrierAlignmentToleranceTicks = TimeSpan.FromSeconds(1.0).Ticks;

    /// <summary>
    /// Hardware decoder keyframe (I-frame) snap tolerance after a seek is issued (3.5 seconds).
    /// </summary>
    public static readonly long KeyframeSnapToleranceTicks = TimeSpan.FromSeconds(3.5).Ticks;

    /// <summary>
    /// Backward position jump smaller than -1.5s is unambiguously an explicit backward user seek.
    /// </summary>
    /// <summary>
    /// How long after a plugin command a contradicting play/pause report is considered a stale in-flight packet (1.5s).
    /// Beyond this it is a genuine user action and is cascaded to the whole room.
    /// </summary>
    public static readonly TimeSpan StalePlaystateGrace = TimeSpan.FromSeconds(1.5);

    public static readonly long ManualBackwardSeekThresholdTicks = TimeSpan.FromSeconds(1.5).Ticks;

    /// <summary>
    /// Forward position jump exceeding wall-clock elapsed time by more than +2.5s is an explicit forward user seek.
    /// </summary>
    public static readonly long ManualForwardSeekExtraThresholdTicks = TimeSpan.FromSeconds(2.5).Ticks;

    /// <summary>
    /// Evaluates an incoming playback report (<c>PlaybackStart</c> or non-automated <c>PlaybackProgress</c>)
    /// for a participant in <paramref name="group"/> and appends resulting remote-control actions.
    /// </summary>
    public void EvaluatePlaybackReport(
        SyncGroup group,
        ParticipantState actor,
        SessionSnapshot report,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        actor.ClientName = report.ClientName;
        actor.DeviceName = report.DeviceName;
        actor.LastSessionCheckInUtc = report.LastPlaybackCheckInUtc;

        if (group.Phase == SyncGroupPhase.PreRollWaiting)
        {
            // Keep waiting viewer(s) paused at the barrier target until the joining viewer finishes the 4s pre-roll.
            var reportedPos = report.PositionTicks ?? actor.LastReportedPositionTicks;
            actor.LastReportedPositionTicks = reportedPos;
            actor.LastReportUtc = nowUtc;
            actor.IsPaused = report.IsPaused;

            if (report.IsPaused && string.Equals(actor.SessionId, group.LeaderSessionId, StringComparison.Ordinal))
            {
                // Lock BarrierTargetTicks to the leader's exact paused frame rather than the coarse pre-pause estimate!
                group.BarrierTargetTicks = Math.Max(0L, reportedPos);
                group.SetAnchor(group.BarrierTargetTicks, isPaused: true, nowUtc);
            }
            else if (!report.IsPaused && ShouldSendBarrierCommand(actor, nowUtc))
            {
                actor.LastBarrierCommandUtc = nowUtc;
                actor.Suppression = CreateSuppression(expectedPaused: true, targetTicks: null, config, nowUtc);
                actions.Add(new SyncAction(SyncActionKind.Pause, actor.SessionId));
            }

            return;
        }

        if (group.Phase == SyncGroupPhase.BarrierAligning)
        {
            EvaluateBarrierReport(group, actor, report, config, nowUtc, actions);
            return;
        }

        EvaluateSyncedReport(group, actor, report, config, nowUtc, actions);
    }

    /// <summary>
    /// Evaluates periodic 1-second watchdog checks for <paramref name="group"/> (pre-roll wait expiry and barrier timeouts).
    /// Returns <see langword="true"/> if the group remains valid, or <see langword="false"/> if a single-viewer
    /// pending pre-roll wait timed out and should be dissolved.
    /// </summary>
    public bool EvaluateWatchdogTick(
        SyncGroup group,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        if (group.Phase == SyncGroupPhase.PreRollWaiting)
        {
            if (group.PreRollWaitDeadlineUtc.HasValue && nowUtc >= group.PreRollWaitDeadlineUtc.Value)
            {
                if (group.Participants.Count >= 2)
                {
                    TransitionToBarrier(group, group.BarrierTargetTicks, config, nowUtc, actions, announceToast: false);
                    return true;
                }

                // Joining client cancelled before starting the main video; release the waiting viewer smoothly.
                foreach (var p in group.Participants.Values)
                {
                    p.IsPaused = false;
                    p.Suppression = CreateSuppression(expectedPaused: false, targetTicks: null, config, nowUtc);
                    actions.Add(new SyncAction(SyncActionKind.Unpause, p.SessionId));
                }

                return false;
            }

            return true;
        }

        if (group.Phase == SyncGroupPhase.BarrierAligning)
        {
            var barrierLimit = TimeSpan.FromSeconds(Math.Max(4, config.BarrierTimeoutSeconds));
            if ((nowUtc - group.BarrierStartedUtc) >= barrierLimit)
            {
                // Demote any participant that still has an unresolved PlayWatch without ever becoming BarrierReady
                // or reporting a real progress tick (e.g., background tab that fired a bare start event and froze),
                // keeping its PlayWatch armed for when the user actually focuses the tab.
                foreach (var kvp in group.PlayWatches)
                {
                    if (kvp.Value.RestartCount == 0
                        && !kvp.Value.HasReceivedProgressReport
                        && group.Participants.TryGetValue(kvp.Key, out var frozen)
                        && !frozen.BarrierReady)
                    {
                        group.Participants.Remove(kvp.Key);
                        if (string.Equals(group.LeaderSessionId, kvp.Key, StringComparison.Ordinal)
                            && group.Participants.Count > 0)
                        {
                            group.LeaderSessionId = group.Participants.Keys.First();
                        }
                    }
                }

                if (group.Participants.Count == 0 && group.PlayWatches.Count > 0)
                {
                    // All invited devices are still unfocused/deferred: exit barrier hold without advancing
                    // a phantom clock so the first focused device starts at BarrierTargetTicks and subsequent
                    // focused devices catch up to its live position.
                    group.PendingLaunchSessionIds.Clear();
                    group.Phase = SyncGroupPhase.Synced;
                    group.SetAnchor(group.BarrierTargetTicks, isPaused: true, nowUtc);
                    return true;
                }

                ReleaseBarrier(group, config, nowUtc, actions, timedOut: true);
                return group.Participants.Count > 0 || group.PlayWatches.Count > 0;
            }

            // Re-nudge any participant that hasn't paused yet if >= 2.0s elapsed since our initial command.
            foreach (var p in group.Participants.Values)
            {
                if (!p.BarrierReady && !p.IsPaused && ShouldSendBarrierCommand(p, nowUtc, minIntervalSeconds: 2.0))
                {
                    IssueBarrierHoldCommands(group, p, p.LastReportedPositionTicks, p.IsPaused, config, nowUtc, actions);
                }
            }

            TryReleaseBarrierIfReady(group, config, nowUtc, actions);
        }

        return group.Participants.Count > 0
            || group.PendingLaunchSessionIds.Count > 0
            || group.PlayWatches.Count > 0;
    }

    /// <summary>
    /// Places <paramref name="group"/> into <see cref="SyncGroupPhase.BarrierAligning"/> targeting
    /// <paramref name="targetPositionTicks"/> and issues initial Pause/Seek alignment commands.
    /// </summary>
    public void TransitionToBarrier(
        SyncGroup group,
        long targetPositionTicks,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions,
        bool announceToast)
    {
        group.Phase = SyncGroupPhase.BarrierAligning;
        group.BarrierTargetTicks = Math.Max(0L, targetPositionTicks);
        group.BarrierStartedUtc = nowUtc;
        group.SetAnchor(group.BarrierTargetTicks, isPaused: true, nowUtc);

        foreach (var p in group.Participants.Values)
        {
            p.BarrierReady = false;
            p.BarrierSeekAttempts = 0;
            p.LastBarrierCommandUtc = null;

            var aligned = Math.Abs(p.LastReportedPositionTicks - group.BarrierTargetTicks) <= InitialBarrierAlignmentToleranceTicks;
            if (p.IsPaused && aligned)
            {
                p.BarrierReady = true;
            }
            else
            {
                IssueBarrierHoldCommands(group, p, p.LastReportedPositionTicks, p.IsPaused, config, nowUtc, actions);
            }

            if (announceToast && config.EnableToastNotifications)
            {
                actions.Add(new SyncAction(
                    SyncActionKind.Toast,
                    p.SessionId,
                    ToastHeader: "ViceBladeSync",
                    ToastText: $"Aligning playback at {FormatTimestamp(group.BarrierTargetTicks)}...",
                    ToastTimeoutMs: 4000));
            }
        }

        TryReleaseBarrierIfReady(group, config, nowUtc, actions);
    }

    /// <summary>
    /// Applies a room-wide operator command (Pause, Resume, Seek, or Barrier Re-Sync) across all participants
    /// in <paramref name="group"/> with appropriate echo-suppression windows.
    /// </summary>
    public long ApplyOperatorControl(
        SyncGroup group,
        GroupControlCommand command,
        long? positionTicks,
        long? deltaTicks,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        var currentPos = group.Phase == SyncGroupPhase.Synced
            ? group.EstimateGroupPositionTicks(nowUtc)
            : group.BarrierTargetTicks;

        var targetPos = positionTicks.HasValue
            ? Math.Max(0L, positionTicks.Value)
            : deltaTicks.HasValue
                ? Math.Max(0L, currentPos + deltaTicks.Value)
                : Math.Max(0L, currentPos);

        switch (command)
        {
            case GroupControlCommand.ReSync:
                TransitionToBarrier(group, targetPos, config, nowUtc, actions, announceToast: true);
                return targetPos;

            case GroupControlCommand.Pause:
                group.PendingLaunchSessionIds.Clear();
                group.Phase = SyncGroupPhase.Synced;
                group.SetAnchor(targetPos, isPaused: true, nowUtc);

                foreach (var p in group.Participants.Values)
                {
                    var pEst = p.EstimatePositionTicks(nowUtc);
                    var align = positionTicks.HasValue
                        || deltaTicks.HasValue
                        || Math.Abs(pEst - targetPos) > TimeSpan.FromSeconds(2.0).Ticks;

                    if (align)
                    {
                        actions.Add(new SyncAction(SyncActionKind.Seek, p.SessionId, PositionTicks: targetPos));
                    }

                    actions.Add(new SyncAction(SyncActionKind.Pause, p.SessionId, DelayMs: align ? 120 : 0));
                    p.IsPaused = true;
                    p.BarrierReady = true;
                    p.LastReportedPositionTicks = align ? targetPos : pEst;
                    p.LastReportUtc = nowUtc;
                    p.Suppression = CreateSuppression(
                        expectedPaused: true,
                        targetTicks: align ? targetPos : null,
                        config,
                        nowUtc);
                }

                return targetPos;

            case GroupControlCommand.Resume:
                if (group.Phase != SyncGroupPhase.Synced)
                {
                    group.BarrierTargetTicks = targetPos;
                    ReleaseBarrier(group, config, nowUtc, actions, timedOut: true);
                    return targetPos;
                }

                group.SetAnchor(targetPos, isPaused: false, nowUtc);
                foreach (var p in group.Participants.Values)
                {
                    var pEst = p.EstimatePositionTicks(nowUtc);
                    var align = positionTicks.HasValue
                        || deltaTicks.HasValue
                        || Math.Abs(pEst - targetPos) > KeyframeSnapToleranceTicks;

                    if (align)
                    {
                        actions.Add(new SyncAction(SyncActionKind.Seek, p.SessionId, PositionTicks: targetPos));
                    }

                    actions.Add(new SyncAction(SyncActionKind.Unpause, p.SessionId, DelayMs: align ? 150 : 0));
                    p.IsPaused = false;
                    p.LastReportedPositionTicks = align ? targetPos : pEst;
                    p.LastReportUtc = nowUtc;
                    p.Suppression = CreateSuppression(
                        expectedPaused: false,
                        targetTicks: align ? targetPos : null,
                        config,
                        nowUtc);
                }

                return targetPos;

            case GroupControlCommand.Seek:
                if (group.Phase != SyncGroupPhase.Synced)
                {
                    TransitionToBarrier(group, targetPos, config, nowUtc, actions, announceToast: true);
                    return targetPos;
                }

                group.SetAnchor(targetPos, group.GroupIsPaused, nowUtc);
                foreach (var p in group.Participants.Values)
                {
                    p.LastReportedPositionTicks = targetPos;
                    p.LastReportUtc = nowUtc;
                    p.Suppression = CreateSuppression(
                        expectedPaused: group.GroupIsPaused,
                        targetTicks: targetPos,
                        config,
                        nowUtc);

                    actions.Add(new SyncAction(SyncActionKind.Seek, p.SessionId, PositionTicks: targetPos));
                    if (group.GroupIsPaused)
                    {
                        actions.Add(new SyncAction(SyncActionKind.Pause, p.SessionId, DelayMs: 150));
                    }

                    if (config.EnableToastNotifications && config.NotifyOnTransportEvents)
                    {
                        actions.Add(new SyncAction(
                            SyncActionKind.Toast,
                            p.SessionId,
                            ToastHeader: "ViceBladeSync",
                            ToastText: $"Room seeked to {FormatTimestamp(targetPos)}",
                            ToastTimeoutMs: 3500));
                    }
                }

                return targetPos;

            default:
                return targetPos;
        }
    }

    private void EvaluateBarrierReport(
        SyncGroup group,
        ParticipantState actor,
        SessionSnapshot report,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        var reportedPos = report.PositionTicks ?? actor.LastReportedPositionTicks;
        actor.LastReportedPositionTicks = reportedPos;
        actor.LastReportUtc = nowUtc;
        actor.IsPaused = report.IsPaused;

        var posDiff = Math.Abs(reportedPos - group.BarrierTargetTicks);
        var tolerance = actor.BarrierSeekAttempts > 0
            ? KeyframeSnapToleranceTicks
            : InitialBarrierAlignmentToleranceTicks;

        if (report.IsPaused && posDiff <= tolerance)
        {
            actor.BarrierReady = true;
        }
        else if (ShouldSendBarrierCommand(actor, nowUtc))
        {
            IssueBarrierHoldCommands(group, actor, reportedPos, report.IsPaused, config, nowUtc, actions);
        }

        TryReleaseBarrierIfReady(group, config, nowUtc, actions);
    }

    private void IssueBarrierHoldCommands(
        SyncGroup group,
        ParticipantState participant,
        long currentPositionTicks,
        bool currentlyPaused,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        participant.LastBarrierCommandUtc = nowUtc;
        var posDiff = Math.Abs(currentPositionTicks - group.BarrierTargetTicks);
        var requiredTolerance = participant.BarrierSeekAttempts > 0
            ? KeyframeSnapToleranceTicks
            : InitialBarrierAlignmentToleranceTicks;
        var needSeek = posDiff > requiredTolerance
            && (participant.BarrierSeekAttempts == 0 || posDiff > TimeSpan.FromSeconds(5.0).Ticks);

        if (needSeek)
        {
            participant.BarrierSeekAttempts++;
            actions.Add(new SyncAction(
                SyncActionKind.Seek,
                participant.SessionId,
                PositionTicks: group.BarrierTargetTicks));
        }

        if (!currentlyPaused || needSeek)
        {
            actions.Add(new SyncAction(
                SyncActionKind.Pause,
                participant.SessionId,
                DelayMs: needSeek ? 150 : 0));
        }

        participant.Suppression = CreateSuppression(
            expectedPaused: true,
            targetTicks: group.BarrierTargetTicks,
            config,
            nowUtc);
    }

    private void TryReleaseBarrierIfReady(
        SyncGroup group,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        if (group.PendingLaunchSessionIds.Count > 0)
        {
            return;
        }

        if (group.Participants.Count == 0)
        {
            return;
        }

        if (group.Participants.Values.All(p => p.BarrierReady))
        {
            ReleaseBarrier(group, config, nowUtc, actions, timedOut: false);
        }
    }

    private void ReleaseBarrier(
        SyncGroup group,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions,
        bool timedOut)
    {
        group.PendingLaunchSessionIds.Clear();
        group.Phase = SyncGroupPhase.Synced;
        if (!group.Participants.ContainsKey(group.LeaderSessionId) && group.Participants.Count > 0)
        {
            group.LeaderSessionId = group.Participants.Keys.First();
        }

        group.SetAnchor(group.BarrierTargetTicks, isPaused: false, nowUtc);

        var memberSummary = string.Join(", ", group.Participants.Values.Select(p => p.UserName).Distinct(StringComparer.OrdinalIgnoreCase));

        foreach (var p in group.Participants.Values)
        {
            var posDiff = Math.Abs(p.LastReportedPositionTicks - group.BarrierTargetTicks);
            if (!timedOut || posDiff <= KeyframeSnapToleranceTicks)
            {
                group.PlayWatches.Remove(p.SessionId);
            }
            var needsFinalSeek = timedOut && posDiff > TimeSpan.FromSeconds(5.0).Ticks;
            if (needsFinalSeek)
            {
                actions.Add(new SyncAction(
                    SyncActionKind.Seek,
                    p.SessionId,
                    PositionTicks: group.BarrierTargetTicks));
            }

            p.BarrierReady = true;
            p.IsPaused = false;
            p.LastReportedPositionTicks = group.BarrierTargetTicks;
            p.LastReportUtc = nowUtc;
            p.Suppression = CreateSuppression(
                expectedPaused: false,
                targetTicks: needsFinalSeek ? group.BarrierTargetTicks : null,
                config,
                nowUtc);

            actions.Add(new SyncAction(
                SyncActionKind.Unpause,
                p.SessionId,
                DelayMs: needsFinalSeek ? 150 : 0));

            if (config.EnableToastNotifications)
            {
                actions.Add(new SyncAction(
                    SyncActionKind.Toast,
                    p.SessionId,
                    ToastHeader: "ViceBladeSync Active",
                    ToastText: $"Synced ({group.Participants.Count} devices: {memberSummary}) @ {FormatTimestamp(group.BarrierTargetTicks)}",
                    ToastTimeoutMs: 5000));
            }
        }
    }

    private void EvaluateSyncedReport(
        SyncGroup group,
        ParticipantState actor,
        SessionSnapshot report,
        PluginConfiguration config,
        DateTimeOffset nowUtc,
        List<SyncAction> actions)
    {
        var prevTicks = actor.LastReportedPositionTicks;
        var prevReportUtc = actor.LastReportUtc;
        var prevPaused = actor.IsPaused;
        var reportedTicks = report.PositionTicks ?? prevTicks;

        // 1. Evaluate Command Suppression Window (absorbs stale pre-command packets & I-frame snaps)
        if (actor.Suppression is { } sup)
        {
            var largeBrandNewJump = Math.Abs(reportedTicks - prevTicks) > TimeSpan.FromSeconds(6.0).Ticks
                && (!sup.TargetPositionTicks.HasValue || Math.Abs(reportedTicks - sup.TargetPositionTicks.Value) > TimeSpan.FromSeconds(6.0).Ticks);

            if (nowUtc >= sup.ExpiresAtUtc || largeBrandNewJump)
            {
                // Either suppression expired OR the user explicitly scrubbed far away from both previous and target positions!
                actor.Suppression = null;
            }
            else if (!sup.ExpectedIsPaused.HasValue && report.IsPaused != group.GroupIsPaused)
            {
                // Playstate already converged earlier and the user explicitly toggled Play/Pause during the
                // brief trailing keyframe-position shield: clear suppression and mirror immediately!
                actor.Suppression = null;
            }
            else
            {
                var pauseMatches = !sup.ExpectedIsPaused.HasValue || report.IsPaused == sup.ExpectedIsPaused.Value;
                var posMatches = !sup.TargetPositionTicks.HasValue
                    || Math.Abs(reportedTicks - sup.TargetPositionTicks.Value) <= sup.PositionToleranceTicks;

                // A play/pause state that contradicts our command is only "stale in-flight" for a short grace
                // period. After that it is a genuine user action (the LAST initiator wins) and must cascade.
                var staleGraceElapsed = !pauseMatches
                    && (nowUtc - sup.CreatedAtUtc) > StalePlaystateGrace;

                if (staleGraceElapsed)
                {
                    actor.Suppression = null;
                }
                else if (!pauseMatches || !posMatches)
                {
                    // Stale pre-command packet or transient mid-seek position: ignore without echoing!
                    return;
                }

                if (!staleGraceElapsed)
                {
                // Client converged to our commanded state! Clear pause expectation so an immediate subsequent
                // manual user pause/unpause is honored right away, while keeping keyframe position shield briefly.
                actor.IsPaused = report.IsPaused;
                actor.LastReportedPositionTicks = reportedTicks;
                actor.LastReportUtc = nowUtc;
                var remainingPosExpiry = nowUtc.AddSeconds(1.2);
                actor.Suppression = sup.TargetPositionTicks.HasValue && remainingPosExpiry < sup.ExpiresAtUtc
                    ? sup with { ExpectedIsPaused = null, ExpiresAtUtc = remainingPosExpiry }
                    : null;
                return;
                }
            }
        }

        var canControl = config.AnyoneCanControlPlayback
            || string.Equals(actor.SessionId, group.LeaderSessionId, StringComparison.Ordinal);

        // 2. Explicit User Pause / Unpause Mirroring
        if (report.IsPaused != group.GroupIsPaused)
        {
            if (canControl)
            {
                actor.IsPaused = report.IsPaused;
                actor.LastReportedPositionTicks = reportedTicks;
                actor.LastReportUtc = nowUtc;
                group.SetAnchor(reportedTicks, report.IsPaused, nowUtc);

                foreach (var peer in group.Participants.Values)
                {
                    if (string.Equals(peer.SessionId, actor.SessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var peerEst = peer.EstimatePositionTicks(nowUtc);
                    var peerDiff = Math.Abs(peerEst - reportedTicks);

                    if (report.IsPaused)
                    {
                        var alignOnPause = peerDiff > TimeSpan.FromSeconds(2.0).Ticks;
                        if (alignOnPause)
                        {
                            actions.Add(new SyncAction(SyncActionKind.Seek, peer.SessionId, PositionTicks: reportedTicks));
                        }

                        actions.Add(new SyncAction(SyncActionKind.Pause, peer.SessionId, DelayMs: alignOnPause ? 120 : 0));
                        peer.IsPaused = true;
                        peer.LastReportedPositionTicks = alignOnPause ? reportedTicks : peerEst;
                        peer.LastReportUtc = nowUtc;
                        peer.Suppression = CreateSuppression(expectedPaused: true, targetTicks: alignOnPause ? reportedTicks : null, config, nowUtc);
                    }
                    else
                    {
                        var alignOnResume = peerDiff > KeyframeSnapToleranceTicks;
                        if (alignOnResume)
                        {
                            actions.Add(new SyncAction(SyncActionKind.Seek, peer.SessionId, PositionTicks: reportedTicks));
                        }

                        actions.Add(new SyncAction(SyncActionKind.Unpause, peer.SessionId, DelayMs: alignOnResume ? 150 : 0));
                        peer.IsPaused = false;
                        peer.LastReportedPositionTicks = alignOnResume ? reportedTicks : peerEst;
                        peer.LastReportUtc = nowUtc;
                        peer.Suppression = CreateSuppression(expectedPaused: false, targetTicks: alignOnResume ? reportedTicks : null, config, nowUtc);
                    }

                    if (config.EnableToastNotifications && config.NotifyOnTransportEvents)
                    {
                        var verb = report.IsPaused ? "Paused" : "Resumed";
                        actions.Add(new SyncAction(
                            SyncActionKind.Toast,
                            peer.SessionId,
                            ToastHeader: "ViceBladeSync",
                            ToastText: $"{verb} by {actor.UserName} ({actor.DeviceName})",
                            ToastTimeoutMs: 3500));
                    }
                }

                return;
            }

            // Non-controller tried to pause/unpause when AnyoneCanControlPlayback is false: snap back to group state.
            var targetTicks = group.EstimateGroupPositionTicks(nowUtc);
            actor.Suppression = CreateSuppression(expectedPaused: group.GroupIsPaused, targetTicks: targetTicks, config, nowUtc);
            if (group.GroupIsPaused)
            {
                actions.Add(new SyncAction(SyncActionKind.Seek, actor.SessionId, PositionTicks: targetTicks));
                actions.Add(new SyncAction(SyncActionKind.Pause, actor.SessionId, DelayMs: 120));
            }
            else
            {
                actions.Add(new SyncAction(SyncActionKind.Seek, actor.SessionId, PositionTicks: targetTicks));
                actions.Add(new SyncAction(SyncActionKind.Unpause, actor.SessionId, DelayMs: 150));
            }

            return;
        }

        // 3. Explicit Manual Seek vs. Buffer Stall Classification
        var wallDeltaTicks = Math.Max(0L, (nowUtc - prevReportUtc).Ticks);
        var posDeltaTicks = reportedTicks - prevTicks;

        var isBackwardJump = posDeltaTicks < -ManualBackwardSeekThresholdTicks;
        var isForwardJump = (prevPaused && report.IsPaused && Math.Abs(posDeltaTicks) > ManualForwardSeekExtraThresholdTicks)
            || posDeltaTicks > (wallDeltaTicks + ManualForwardSeekExtraThresholdTicks);

        if ((isBackwardJump || isForwardJump) && canControl)
        {
            actor.LastReportedPositionTicks = reportedTicks;
            actor.LastReportUtc = nowUtc;
            actor.IsPaused = report.IsPaused;
            group.SetAnchor(reportedTicks, group.GroupIsPaused, nowUtc);

            foreach (var peer in group.Participants.Values)
            {
                if (string.Equals(peer.SessionId, actor.SessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                peer.LastReportedPositionTicks = reportedTicks;
                peer.LastReportUtc = nowUtc;
                peer.Suppression = CreateSuppression(
                    expectedPaused: group.GroupIsPaused,
                    targetTicks: reportedTicks,
                    config,
                    nowUtc);

                actions.Add(new SyncAction(SyncActionKind.Seek, peer.SessionId, PositionTicks: reportedTicks));
                if (group.GroupIsPaused)
                {
                    actions.Add(new SyncAction(SyncActionKind.Pause, peer.SessionId, DelayMs: 150));
                }

                if (config.EnableToastNotifications && config.NotifyOnTransportEvents)
                {
                    actions.Add(new SyncAction(
                        SyncActionKind.Toast,
                        peer.SessionId,
                        ToastHeader: "ViceBladeSync",
                        ToastText: $"Seeked to {FormatTimestamp(reportedTicks)} by {actor.UserName}",
                        ToastTimeoutMs: 3500));
                }
            }

            return;
        }

        // 4. Routine Heartbeat Progress & Wide-Drift Corrective Seek (Buffer-Stall Safe)
        actor.LastReportedPositionTicks = reportedTicks;
        actor.LastReportUtc = nowUtc;
        actor.IsPaused = report.IsPaused;

        if (group.GroupIsPaused)
        {
            return;
        }

        var groupPosTicks = group.EstimateGroupPositionTicks(nowUtc);
        var driftTicks = Math.Abs(reportedTicks - groupPosTicks);
        var thresholdTicks = TimeSpan.FromSeconds(Math.Max(1.5, config.DriftThresholdSeconds)).Ticks;

        if (driftTicks <= thresholdTicks)
        {
            return;
        }

        // Enforce per-session corrective cooldown (default 15s) to prevent Seek Death Spirals on I-frame snaps.
        var cooldown = TimeSpan.FromSeconds(Math.Max(5, config.CorrectiveSeekCooldownSeconds));
        if (actor.LastCorrectiveSeekUtc.HasValue && (nowUtc - actor.LastCorrectiveSeekUtc.Value) < cooldown)
        {
            return;
        }

        // Avoid hammering a client whose decoder is actively frozen at posDelta == 0 right now unless drift exceeds 12s.
        // Only a *brief* freeze (heartbeat gap <= 8s) is treated as a transient buffer stall. Real clients heartbeat
        // every ~10s, so an unchanged position across a longer gap means the client has been stuck for the whole
        // interval and must be corrected (previously such laggards were left 10s+ behind with zero correction).
        var activelyFrozen = wallDeltaTicks > TimeSpan.FromSeconds(1.0).Ticks
            && wallDeltaTicks <= TimeSpan.FromSeconds(8.0).Ticks
            && posDeltaTicks == 0;
        if (activelyFrozen && driftTicks < TimeSpan.FromSeconds(12).Ticks)
        {
            return;
        }

        actor.LastCorrectiveSeekUtc = nowUtc;
        actor.LastReportedPositionTicks = groupPosTicks;
        actor.LastReportUtc = nowUtc;
        actor.Suppression = CreateSuppression(
            expectedPaused: false,
            targetTicks: groupPosTicks,
            config,
            nowUtc);

        actions.Add(new SyncAction(
            SyncActionKind.Seek,
            actor.SessionId,
            PositionTicks: groupPosTicks));
    }

    public static CommandSuppressionWindow CreateSuppression(
        bool? expectedPaused,
        long? targetTicks,
        PluginConfiguration config,
        DateTimeOffset nowUtc)
    {
        var windowSeconds = Math.Clamp(config.CommandSuppressionSeconds, 2.0, 20.0);
        return new CommandSuppressionWindow(
            ExpectedIsPaused: expectedPaused,
            TargetPositionTicks: targetTicks,
            PositionToleranceTicks: KeyframeSnapToleranceTicks,
            CreatedAtUtc: nowUtc,
            ExpiresAtUtc: nowUtc.AddSeconds(windowSeconds));
    }

    public static string FormatTimestamp(long ticks)
    {
        var ts = TimeSpan.FromTicks(Math.Max(0L, ticks));
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private static bool ShouldSendBarrierCommand(ParticipantState participant, DateTimeOffset nowUtc, double minIntervalSeconds = 1.5)
    {
        return !participant.LastBarrierCommandUtc.HasValue
            || (nowUtc - participant.LastBarrierCommandUtc.Value) >= TimeSpan.FromSeconds(minIntervalSeconds);
    }
}
