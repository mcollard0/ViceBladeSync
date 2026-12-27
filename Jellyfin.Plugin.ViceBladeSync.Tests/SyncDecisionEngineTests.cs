using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.ViceBladeSync.Configuration;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using Xunit;

namespace Jellyfin.Plugin.ViceBladeSync.Tests;

public class SyncDecisionEngineTests
{
    private static readonly Guid MovieId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static long Sec(double s) => (long)(s * TimeSpan.TicksPerSecond);

    private static (SyncGroup Group, ParticipantState P1, ParticipantState P2) CreateTwoMemberGroup(
        DateTimeOffset t0,
        long startTicks,
        SyncGroupPhase phase = SyncGroupPhase.Synced,
        bool isPaused = false)
    {
        var group = new SyncGroup
        {
            ItemId = MovieId,
            ItemName = "Blade Runner 2049",
            LeaderSessionId = "sess-tv",
            Phase = phase,
            BarrierTargetTicks = startTicks,
            BarrierStartedUtc = t0,
        };
        group.SetAnchor(startTicks, isPaused, t0);

        var p1 = new ParticipantState
        {
            SessionId = "sess-tv",
            UserId = UserA,
            UserName = "Michael",
            ClientName = "Jellyfin Android TV",
            DeviceName = "Onn 4K Pro",
            DeviceId = "dev-tv",
            LastReportedPositionTicks = startTicks,
            LastReportUtc = t0,
            LastSessionCheckInUtc = t0,
            IsPaused = isPaused,
            BarrierReady = phase == SyncGroupPhase.Synced,
        };

        var p2 = new ParticipantState
        {
            SessionId = "sess-web",
            UserId = UserB,
            UserName = "Guest",
            ClientName = "Jellyfin Web",
            DeviceName = "Chrome Desktop",
            DeviceId = "dev-web",
            LastReportedPositionTicks = startTicks,
            LastReportUtc = t0,
            LastSessionCheckInUtc = t0,
            IsPaused = isPaused,
            BarrierReady = phase == SyncGroupPhase.Synced,
        };

        group.Participants[p1.SessionId] = p1;
        group.Participants[p2.SessionId] = p2;
        return (group, p1, p2);
    }

    private static SessionSnapshot Snap(
        ParticipantState p,
        long posTicks,
        bool isPaused,
        DateTimeOffset now)
    {
        return new SessionSnapshot(
            SessionId: p.SessionId,
            UserId: p.UserId,
            UserName: p.UserName,
            ClientName: p.ClientName,
            DeviceName: p.DeviceName,
            DeviceId: p.DeviceId,
            SupportsMediaControl: true,
            NowPlayingItemId: MovieId,
            NowPlayingItemName: "Blade Runner 2049",
            PositionTicks: posTicks,
            IsPaused: isPaused,
            LastPlaybackCheckInUtc: now);
    }

    [Fact]
    public void BarrierStart_PreservesMidEpisodeResumeTimestamp_AndAcceptsKeyframeSnap()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var resumeTicks = Sec(1395); // 23:15 resume point

        var (group, p1, p2) = CreateTwoMemberGroup(t0, resumeTicks, SyncGroupPhase.BarrierAligning, isPaused: false);
        p2.LastReportedPositionTicks = Sec(0); // Follower just launched at 0:00

        var initActions = new List<SyncAction>();
        engine.TransitionToBarrier(group, resumeTicks, config, t0, initActions, announceToast: true);

        // Both receive Pause, and p2 (at 0:00) receives Seek(23:15)
        Assert.Contains(initActions, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == "sess-tv");
        Assert.Contains(initActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "sess-web" && a.PositionTicks == resumeTicks);
        Assert.Contains(initActions, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == "sess-web");
        Assert.Equal(SyncGroupPhase.BarrierAligning, group.Phase);

        // p1 reports paused at 23:15
        var step1Actions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, resumeTicks, isPaused: true, t0.AddSeconds(1)), config, t0.AddSeconds(1), step1Actions);
        Assert.Equal(SyncGroupPhase.BarrierAligning, group.Phase);
        Assert.DoesNotContain(step1Actions, a => a.Kind == SyncActionKind.Unpause);

        // p2 reports paused at keyframe 23:13.2 (-1.8s I-frame snap) -> should converge & release barrier!
        var step2Actions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(1393.2), isPaused: true, t0.AddSeconds(2)), config, t0.AddSeconds(2), step2Actions);

        Assert.Equal(SyncGroupPhase.Synced, group.Phase);
        Assert.False(group.GroupIsPaused);
        Assert.Equal(resumeTicks, group.AnchorPositionTicks);
        Assert.Contains(step2Actions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-tv");
        Assert.Contains(step2Actions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-web");
    }

    [Fact]
    public void BarrierStart_ReleasesOnWatchdogTimeout_WhenFollowerTakesTooLong()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { BarrierTimeoutSeconds = 10 };
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var (group, p1, _) = CreateTwoMemberGroup(t0, Sec(30), SyncGroupPhase.BarrierAligning, isPaused: true);
        p1.BarrierReady = true;

        var actions = new List<SyncAction>();
        var keepAlive = engine.EvaluateWatchdogTick(group, config, t0.AddSeconds(11), actions);

        Assert.True(keepAlive);
        Assert.Equal(SyncGroupPhase.Synced, group.Phase);
        Assert.Equal(2, actions.Count(a => a.Kind == SyncActionKind.Unpause));
    }

    [Fact]
    public void PreRollWaiting_UnpausesSoloViewer_IfJoiningClientCancelsBeforeDeadline()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);

        var group = new SyncGroup
        {
            ItemId = MovieId,
            ItemName = "Dune",
            LeaderSessionId = "sess-tv",
            Phase = SyncGroupPhase.PreRollWaiting,
            BarrierTargetTicks = Sec(20),
            BarrierStartedUtc = t0,
            PreRollWaitDeadlineUtc = t0.AddSeconds(10),
        };
        group.Participants["sess-tv"] = new ParticipantState
        {
            SessionId = "sess-tv",
            UserId = UserA,
            UserName = "Michael",
            ClientName = "Jellyfin Android TV",
            DeviceName = "Onn 4K Pro",
            DeviceId = "dev-tv",
            LastReportedPositionTicks = Sec(20),
            LastReportUtc = t0,
            LastSessionCheckInUtc = t0,
            IsPaused = true,
        };

        var actions = new List<SyncAction>();
        var keepAlive = engine.EvaluateWatchdogTick(group, config, t0.AddSeconds(11), actions);

        Assert.False(keepAlive);
        Assert.Contains(actions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-tv");
    }

    [Fact]
    public void AnyoneCanPauseAndUnpause_WithSuppressionAbsorbingStaleInFlightPackets()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = true };
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var (group, p1, p2) = CreateTwoMemberGroup(t0, Sec(100));

        // Follower p2 pauses at 105s
        var pauseActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(105), isPaused: true, t0.AddSeconds(5)), config, t0.AddSeconds(5), pauseActions);

        Assert.True(group.GroupIsPaused);
        Assert.Contains(pauseActions, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == "sess-tv");

        // Stale in-flight heartbeat from p1 (still reporting IsPaused=false from 200ms before command arrived) -> MUST NOT echo-unpause!
        var staleActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(105.1), isPaused: false, t0.AddSeconds(5.2)), config, t0.AddSeconds(5.2), staleActions);
        Assert.Empty(staleActions);
        Assert.True(group.GroupIsPaused);

        // p1 reports paused confirmation -> absorbed cleanly
        var confirmActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(105), isPaused: true, t0.AddSeconds(5.6)), config, t0.AddSeconds(5.6), confirmActions);
        Assert.Empty(confirmActions);

        // 0.5s later p1 manually hits Play/Unpause -> honored immediately even within original 5s window!
        var resumeActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(105), isPaused: false, t0.AddSeconds(6.1)), config, t0.AddSeconds(6.1), resumeActions);
        Assert.False(group.GroupIsPaused);
        Assert.Contains(resumeActions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-web");
    }

    [Fact]
    public void ManualForwardAndBackwardSeeks_MirrorToPeers_WithoutKeyframeEchoPingPong()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = true };
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var (group, p1, p2) = CreateTwoMemberGroup(t0, Sec(100));

        // p2 scrubs forward +3 minutes to 280s after 2s wall-clock
        var fwdActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(280), isPaused: false, t0.AddSeconds(2)), config, t0.AddSeconds(2), fwdActions);

        Assert.Contains(fwdActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "sess-tv" && a.PositionTicks == Sec(280));
        Assert.Equal(Sec(280), group.AnchorPositionTicks);

        // p1's ExoPlayer snaps to keyframe 277.8s (-2.2s I-frame offset) -> MUST NOT trigger a backward seek echo!
        var snapActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(277.8), isPaused: false, t0.AddSeconds(2.5)), config, t0.AddSeconds(2.5), snapActions);
        Assert.Empty(snapActions);

        // Later (at t+10s, outside suppression), p1 manually rewinds -60s from ~288s back to 228s
        var bwdActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(228), isPaused: false, t0.AddSeconds(10)), config, t0.AddSeconds(10), bwdActions);
        Assert.Contains(bwdActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "sess-web" && a.PositionTicks == Sec(228));
    }

    [Fact]
    public void BufferStall_NeverDragsRoomBackward_AndRespects15SecondCorrectiveCooldown()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration
        {
            AnyoneCanControlPlayback = true,
            DriftThresholdSeconds = 4.0,
            CorrectiveSeekCooldownSeconds = 15,
        };
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var (group, p1, p2) = CreateTwoMemberGroup(t0, Sec(100));

        // At t+6s, p2 froze completely at 100s (0s progress over 6s wall clock -> active buffer freeze).
        // Must neither rewind p1 NOR hammer p2 while actively frozen at 0 delta (<12s).
        var freezeActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(100), isPaused: false, t0.AddSeconds(6)), config, t0.AddSeconds(6), freezeActions);
        Assert.Empty(freezeActions);
        Assert.Equal(Sec(106), group.EstimateGroupPositionTicks(t0.AddSeconds(6)));

        // At t+8s, p2's buffer refills and starts advancing again (at 101.5s while group is at 108s -> 6.5s lag > 4s threshold).
        // Now p2 receives ONE forward corrective seek to 108s (and p1 is untouched!).
        var recoverActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(101.5), isPaused: false, t0.AddSeconds(8)), config, t0.AddSeconds(8), recoverActions);
        var seek = Assert.Single(recoverActions);
        Assert.Equal(SyncActionKind.Seek, seek.Kind);
        Assert.Equal("sess-web", seek.TargetSessionId);
        Assert.Equal(Sec(108), seek.PositionTicks);

        // At t+16s (only 8s after corrective seek -> inside 15s cooldown), even if p2 is 5s behind (at 111s vs group 116s),
        // corrective seek cooldown prevents a Seek Death Spiral!
        var cooldownActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(111), isPaused: false, t0.AddSeconds(16)), config, t0.AddSeconds(16), cooldownActions);
        Assert.Empty(cooldownActions);

        // At t+25s (17s after corrective seek -> cooldown expired), p2 lagging at 118s vs group 125s receives corrective seek.
        var postCooldownActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(118), isPaused: false, t0.AddSeconds(25)), config, t0.AddSeconds(25), postCooldownActions);
        var seek2 = Assert.Single(postCooldownActions);
        Assert.Equal(SyncActionKind.Seek, seek2.Kind);
        Assert.Equal("sess-web", seek2.TargetSessionId);
        Assert.Equal(Sec(125), seek2.PositionTicks);
    }

    [Fact]
    public void LargeManualSeek_ImmediatelyAfterUnpauseSuppression_BreaksSuppressionAndMirrors()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = true };
        var t0 = new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero);
        var (group, p1, p2) = CreateTwoMemberGroup(t0, Sec(20), isPaused: true);

        // p1 unpauses at 20s -> puts p2 into a 5s suppression window
        var unpauseActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(20), isPaused: false, t0.AddSeconds(1)), config, t0.AddSeconds(1), unpauseActions);
        Assert.Contains(unpauseActions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-web");

        // Just 1.5s later (still inside p2's 5s window!), p2 scrubs forward to 180s
        var seekActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(180), isPaused: false, t0.AddSeconds(2.5)), config, t0.AddSeconds(2.5), seekActions);
        Assert.Contains(seekActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "sess-tv" && a.PositionTicks == Sec(180));
        Assert.Equal(Sec(180), group.AnchorPositionTicks);
    }
}
