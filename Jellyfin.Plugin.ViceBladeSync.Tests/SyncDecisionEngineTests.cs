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
    private static readonly Guid UserC = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid UserD = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private static long Sec(double s) => (long)(s * TimeSpan.TicksPerSecond);

    private static (SyncGroup Group, ParticipantState P1, ParticipantState P2) CreateTwoMemberGroup(
        DateTimeOffset t0,
        long startTicks,
        SyncGroupPhase phase = SyncGroupPhase.Synced,
        bool isPaused = false)
    {
        var list = CreateMultiMemberGroup(t0, startTicks, count: 2, phase: phase, isPaused: isPaused);
        return (list.Group, list.Members[0], list.Members[1]);
    }

    private static (SyncGroup Group, List<ParticipantState> Members) CreateMultiMemberGroup(
        DateTimeOffset t0,
        long startTicks,
        int count,
        SyncGroupPhase phase = SyncGroupPhase.Synced,
        bool isPaused = false)
    {
        var specs = new (string Sid, Guid Uid, string User, string Client, string Device)[]
        {
            ("sess-tv", UserA, "Michael", "Jellyfin Android TV", "Onn 4K Pro"),
            ("sess-web", UserB, "Guest", "Jellyfin Web", "Chrome Desktop"),
            ("sess-ios", UserC, "Sarah", "Jellyfin Mobile (iOS)", "iPhone 16 Pro"),
            ("sess-and", UserD, "Alex", "Jellyfin for Android", "Galaxy S26 Ultra"),
            ("sess-jmp", UserA, "Michael", "Jellyfin Media Player", "HTPC"),
        };

        var group = new SyncGroup
        {
            ItemId = MovieId,
            ItemName = "Blade Runner 2049",
            LeaderSessionId = specs[0].Sid,
            Phase = phase,
            BarrierTargetTicks = startTicks,
            BarrierStartedUtc = t0,
        };
        group.SetAnchor(startTicks, isPaused, t0);

        var members = new List<ParticipantState>(count);
        for (var i = 0; i < count; i++)
        {
            var sp = specs[i % specs.Length];
            var sid = i < specs.Length ? sp.Sid : $"{sp.Sid}-{i}";
            var p = new ParticipantState
            {
                SessionId = sid,
                UserId = sp.Uid,
                UserName = sp.User,
                ClientName = sp.Client,
                DeviceName = sp.Device,
                DeviceId = $"dev-{sid}",
                LastReportedPositionTicks = startTicks,
                LastReportUtc = t0,
                LastSessionCheckInUtc = t0,
                IsPaused = isPaused,
                BarrierReady = phase == SyncGroupPhase.Synced,
            };
            group.Participants[p.SessionId] = p;
            members.Add(p);
        }

        return (group, members);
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
            DeviceName: p.DeviceId,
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

        var freezeActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(100), isPaused: false, t0.AddSeconds(6)), config, t0.AddSeconds(6), freezeActions);
        Assert.Empty(freezeActions);
        Assert.Equal(Sec(106), group.EstimateGroupPositionTicks(t0.AddSeconds(6)));

        var recoverActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(101.5), isPaused: false, t0.AddSeconds(8)), config, t0.AddSeconds(8), recoverActions);
        var seek = Assert.Single(recoverActions);
        Assert.Equal(SyncActionKind.Seek, seek.Kind);
        Assert.Equal("sess-web", seek.TargetSessionId);
        Assert.Equal(Sec(108), seek.PositionTicks);

        var cooldownActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(111), isPaused: false, t0.AddSeconds(16)), config, t0.AddSeconds(16), cooldownActions);
        Assert.Empty(cooldownActions);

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

        var unpauseActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p1, Snap(p1, Sec(20), isPaused: false, t0.AddSeconds(1)), config, t0.AddSeconds(1), unpauseActions);
        Assert.Contains(unpauseActions, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "sess-web");

        var seekActions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, p2, Snap(p2, Sec(180), isPaused: false, t0.AddSeconds(2.5)), config, t0.AddSeconds(2.5), seekActions);
        Assert.Contains(seekActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "sess-tv" && a.PositionTicks == Sec(180));
        Assert.Equal(Sec(180), group.AnchorPositionTicks);
    }

    [Fact]
    public void RepeatedPauseUnpauseCycles_120Iterations_FourMixedClients_ZeroEchoOscillations()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = true };
        var now = new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.Zero);
        var (group, members) = CreateMultiMemberGroup(now, Sec(60), count: 4);

        var mediaPos = Sec(60);

        for (var cycle = 0; cycle < 120; cycle++)
        {
            // Advance 3.5 seconds of normal playback before pausing
            now = now.AddSeconds(3.5);
            mediaPos += Sec(3.5);

            var pauser = members[cycle % members.Count];
            var pauseActions = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, pauser, Snap(pauser, mediaPos, isPaused: true, now), config, now, pauseActions);

            Assert.True(group.GroupIsPaused);
            Assert.Equal(members.Count - 1, pauseActions.Count(a => a.Kind == SyncActionKind.Pause));

            // Every peer sends a stale pre-command playing tick 150ms later, followed by paused confirmation 400ms later
            foreach (var peer in members.Where(m => m.SessionId != pauser.SessionId))
            {
                var stale = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, mediaPos + Sec(0.15), isPaused: false, now.AddMilliseconds(150)),
                    config,
                    now.AddMilliseconds(150),
                    stale);
                Assert.Empty(stale);
                Assert.True(group.GroupIsPaused);

                var confirm = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, mediaPos, isPaused: true, now.AddMilliseconds(400)),
                    config,
                    now.AddMilliseconds(400),
                    confirm);
                Assert.Empty(confirm);
            }

            // Hold paused for 1.8s, then a DIFFERENT participant unpauses
            now = now.AddSeconds(1.8);
            var resumer = members[(cycle + 1) % members.Count];
            var resumeActions = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, resumer, Snap(resumer, mediaPos, isPaused: false, now), config, now, resumeActions);

            Assert.False(group.GroupIsPaused);
            Assert.Equal(members.Count - 1, resumeActions.Count(a => a.Kind == SyncActionKind.Unpause));

            // Stale paused packets & playing confirmations from peers must emit zero echo commands
            foreach (var peer in members.Where(m => m.SessionId != resumer.SessionId))
            {
                var stalePaused = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, mediaPos, isPaused: true, now.AddMilliseconds(180)),
                    config,
                    now.AddMilliseconds(180),
                    stalePaused);
                Assert.Empty(stalePaused);
                Assert.False(group.GroupIsPaused);

                var confirmPlay = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, mediaPos + Sec(0.25), isPaused: false, now.AddMilliseconds(450)),
                    config,
                    now.AddMilliseconds(450),
                    confirmPlay);
                Assert.Empty(confirmPlay);
            }
        }
    }

    [Fact]
    public void RepeatedBidirectionalSeeks_150Iterations_WithRandomHardwareKeyframeSnaps_ZeroPingPong()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = true };
        var now = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero);
        var (group, members) = CreateMultiMemberGroup(now, Sec(300), count: 4);
        var rng = new Random(20261227);

        var currentPosSec = 300.0;

        for (var iter = 0; iter < 150; iter++)
        {
            // Advance wall clock between 1.0s and 9.0s (testing seeks both inside and outside prior suppression windows!)
            var dt = 1.0 + (rng.NextDouble() * 8.0);
            now = now.AddSeconds(dt);
            if (!group.GroupIsPaused)
            {
                currentPosSec += dt;
            }

            // Pick a target position at least 20s away (forward or backward) within a 2.5h movie
            double targetSec;
            do
            {
                targetSec = 30.0 + (rng.NextDouble() * 8900.0);
            }
            while (Math.Abs(targetSec - currentPosSec) < 25.0);

            var seeker = members[iter % members.Count];
            var targetTicks = Sec(targetSec);
            var seekActions = new List<SyncAction>();

            engine.EvaluatePlaybackReport(
                group,
                seeker,
                Snap(seeker, targetTicks, isPaused: group.GroupIsPaused, now),
                config,
                now,
                seekActions);

            Assert.Equal(targetTicks, group.AnchorPositionTicks);
            Assert.Equal(members.Count - 1, seekActions.Count(a => a.Kind == SyncActionKind.Seek));

            currentPosSec = targetSec;

            // Every peer snaps to a random hardware keyframe offset in [-3.1s .. +3.1s] and sends two progress ticks
            foreach (var peer in members.Where(m => m.SessionId != seeker.SessionId))
            {
                var iframeOffsetSec = (rng.NextDouble() * 6.2) - 3.1;
                var snappedTicks1 = Math.Max(0L, Sec(targetSec + iframeOffsetSec));
                var echo1 = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, snappedTicks1, isPaused: group.GroupIsPaused, now.AddMilliseconds(250)),
                    config,
                    now.AddMilliseconds(250),
                    echo1);
                Assert.Empty(echo1);

                var snappedTicks2 = group.GroupIsPaused ? snappedTicks1 : snappedTicks1 + Sec(0.4);
                var echo2 = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    peer,
                    Snap(peer, snappedTicks2, isPaused: group.GroupIsPaused, now.AddMilliseconds(650)),
                    config,
                    now.AddMilliseconds(650),
                    echo2);
                Assert.Empty(echo2);
            }
        }
    }

    [Fact]
    public void TwoHourMovieSimulation_7200Steps_MixedHeartbeatCadencesAnd30Stalls_MonotonicClockAndCooldownCompliance()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration
        {
            AnyoneCanControlPlayback = true,
            DriftThresholdSeconds = 4.0,
            CorrectiveSeekCooldownSeconds = 15,
        };
        var t0 = new DateTimeOffset(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
        var (group, members) = CreateMultiMemberGroup(t0, Sec(0), count: 3);

        var tv = members[0];   // reports every 3s
        var web = members[1];  // reports every 10s
        var ios = members[2];  // reports every 5s, experiences 30 network stalls

        var simPos = new Dictionary<string, double>
        {
            [tv.SessionId] = 0.0,
            [web.SessionId] = 0.0,
            [ios.SessionId] = 0.0,
        };

        var correctiveSeekTimes = new List<DateTimeOffset>();
        var previousGroupClockTicks = 0L;

        for (var sec = 1; sec <= 7200; sec++)
        {
            var now = t0.AddSeconds(sec);

            // Healthy TV and Web advance at 1.0x
            simPos[tv.SessionId] += 1.0;
            simPos[web.SessionId] += 1.0;

            // Every 240s, iOS experiences an 8-second complete freeze followed by sluggish 0.5x recovery
            var phaseInCycle = sec % 240;
            if (phaseInCycle is >= 40 and < 48)
            {
                // Frozen buffer (0 advance)
            }
            else if (phaseInCycle is >= 48 and < 68)
            {
                // Sluggish 0.5x decode catchup
                simPos[ios.SessionId] += 0.5;
            }
            else
            {
                simPos[ios.SessionId] += 1.0;
            }

            // Group clock must NEVER move backward due to a stalling peer
            var groupTicks = group.EstimateGroupPositionTicks(now);
            Assert.True(groupTicks >= previousGroupClockTicks, $"Group clock rewound at t={sec}s!");
            previousGroupClockTicks = groupTicks;

            // Fire client heartbeats on their realistic cadences
            if (sec % 3 == 0)
            {
                var tvActions = new List<SyncAction>();
                engine.EvaluatePlaybackReport(group, tv, Snap(tv, Sec(simPos[tv.SessionId]), false, now), config, now, tvActions);
                Assert.Empty(tvActions); // Healthy TV must never be disturbed!
            }

            if (sec % 10 == 0)
            {
                var webActions = new List<SyncAction>();
                engine.EvaluatePlaybackReport(group, web, Snap(web, Sec(simPos[web.SessionId]), false, now), config, now, webActions);
                Assert.Empty(webActions); // Healthy Web must never be disturbed!
            }

            if (sec % 5 == 0)
            {
                var iosActions = new List<SyncAction>();
                engine.EvaluatePlaybackReport(group, ios, Snap(ios, Sec(simPos[ios.SessionId]), false, now), config, now, iosActions);

                // Healthy peers must NEVER receive rewind seeks when iOS stalls
                Assert.DoesNotContain(iosActions, a => a.TargetSessionId != ios.SessionId);

                foreach (var seek in iosActions.Where(a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == ios.SessionId))
                {
                    if (correctiveSeekTimes.Count > 0)
                    {
                        var gap = now - correctiveSeekTimes[^1];
                        Assert.True(
                            gap >= TimeSpan.FromSeconds(config.CorrectiveSeekCooldownSeconds),
                            $"Corrective seek cooldown violated: gap was {gap.TotalSeconds}s (< {config.CorrectiveSeekCooldownSeconds}s)");
                    }

                    correctiveSeekTimes.Add(now);
                    // Simulate iOS decoder snapping within -1.6s keyframe of commanded corrective position
                    simPos[ios.SessionId] = ((seek.PositionTicks ?? 0L) / (double)TimeSpan.TicksPerSecond) - 1.6;
                }
            }
        }

        // Confirm all 30 stall episodes triggered controlled forward corrective resyncs without a single death spiral
        Assert.InRange(correctiveSeekTimes.Count, 25, 60);
    }

    [Theory]
    [InlineData(2, 0.0)]
    [InlineData(3, 45.5)]
    [InlineData(4, 1395.0)]
    [InlineData(5, 5120.25)]
    public void RepeatedBarrierAlignments_25IterationsPerTopology_WithDroppedInitialPauseAndKeyframeJitter(
        int clientCount,
        double targetResumeSeconds)
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { BarrierTimeoutSeconds = 12 };
        var rng = new Random((clientCount * 1000) + (int)targetResumeSeconds);

        for (var rep = 0; rep < 25; rep++)
        {
            var t0 = new DateTimeOffset(2026, 12, 27, 21, 0, 0, TimeSpan.Zero).AddMinutes(rep * 5);
            var targetTicks = Sec(targetResumeSeconds);
            var (group, members) = CreateMultiMemberGroup(t0, targetTicks, clientCount, SyncGroupPhase.BarrierAligning, isPaused: false);

            // Scatter initial member positions (e.g., followers starting at 0:00 or stale resume points)
            for (var i = 1; i < members.Count; i++)
            {
                members[i].LastReportedPositionTicks = i % 2 == 0 ? 0L : Sec(rng.NextDouble() * 300.0);
            }

            var initActions = new List<SyncAction>();
            engine.TransitionToBarrier(group, targetTicks, config, t0, initActions, announceToast: true);
            Assert.Equal(SyncGroupPhase.BarrierAligning, group.Phase);

            // Simulate member[1] (Android TV ExoPlayer) ignoring the very first 0ms Pause command -> watchdog re-nudges at t+2.2s
            var nudgeActions = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, members[1], Snap(members[1], Sec(0.8), isPaused: false, t0.AddSeconds(0.5)), config, t0.AddSeconds(0.5), nudgeActions);
            var watchdogActions = new List<SyncAction>();
            engine.EvaluateWatchdogTick(group, config, t0.AddSeconds(2.5), watchdogActions);
            Assert.Contains(watchdogActions, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == members[1].SessionId);

            // Now each member converges to paused within hardware keyframe tolerance
            for (var i = 0; i < members.Count; i++)
            {
                var m = members[i];
                var snapOffset = m.BarrierSeekAttempts > 0 ? ((rng.NextDouble() * 5.0) - 2.5) : ((rng.NextDouble() * 1.4) - 0.7);
                var reportedTicks = Math.Max(0L, Sec(targetResumeSeconds + snapOffset));
                var stepActions = new List<SyncAction>();
                engine.EvaluatePlaybackReport(
                    group,
                    m,
                    Snap(m, reportedTicks, isPaused: true, t0.AddSeconds(3.0 + (i * 0.3))),
                    config,
                    t0.AddSeconds(3.0 + (i * 0.3)),
                    stepActions);

                if (i < members.Count - 1)
                {
                    Assert.Equal(SyncGroupPhase.BarrierAligning, group.Phase);
                }
                else
                {
                    Assert.Equal(SyncGroupPhase.Synced, group.Phase);
                    Assert.False(group.GroupIsPaused);
                    Assert.Equal(targetTicks, group.AnchorPositionTicks);
                    Assert.Equal(members.Count, stepActions.Count(a => a.Kind == SyncActionKind.Unpause));
                }
            }
        }
    }

    [Fact]
    public void PreRollWaiting_60Repetitions_LocksOntoExactLeaderPausedFrame_AndAlignsFollowerPrecisely()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var rng = new Random(99);

        for (var rep = 0; rep < 60; rep++)
        {
            var t0 = new DateTimeOffset(2026, 12, 27, 22, 0, 0, TimeSpan.Zero).AddMinutes(rep);
            var coarseEstimateSec = 10.0 + (rng.NextDouble() * 45.0);
            var exactPausedFrameSec = Math.Max(1.0, coarseEstimateSec + ((rng.NextDouble() * 9.0) - 3.0));

            var (group, leader, joiner) = CreateTwoMemberGroup(t0, Sec(coarseEstimateSec), SyncGroupPhase.PreRollWaiting, isPaused: false);
            group.Participants.Remove(joiner.SessionId); // Joiner is still watching the 4s pre-roll bumper

            // Leader pauses and reports its true exact video frame
            var waitActions = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, leader, Snap(leader, Sec(exactPausedFrameSec), isPaused: true, t0.AddSeconds(0.4)), config, t0.AddSeconds(0.4), waitActions);
            Assert.Equal(Sec(exactPausedFrameSec), group.BarrierTargetTicks);

            // 4s later, joiner finishes pre-roll and starts main feature at 0:00
            joiner.LastReportedPositionTicks = 0L;
            joiner.IsPaused = false;
            group.Participants[joiner.SessionId] = joiner;

            var barrierActions = new List<SyncAction>();
            engine.TransitionToBarrier(group, group.BarrierTargetTicks, config, t0.AddSeconds(4.4), barrierActions, announceToast: true);

            // Leader is ALREADY paused at exactPausedFrameSec (0.0s diff <= 1.0s) so leader is immediately BarrierReady!
            Assert.True(leader.BarrierReady);
            // Joiner (at 0:00) must receive Seek(exactPausedFrameSec) + Pause
            Assert.Contains(barrierActions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == joiner.SessionId && a.PositionTicks == Sec(exactPausedFrameSec));

            // Joiner reports paused at exactPausedFrameSec (-0.4s keyframe) -> instant synchronized Unpause!
            var releaseActions = new List<SyncAction>();
            engine.EvaluatePlaybackReport(
                group,
                joiner,
                Snap(joiner, Sec(Math.Max(0.0, exactPausedFrameSec - 0.4)), isPaused: true, t0.AddSeconds(5.0)),
                config,
                t0.AddSeconds(5.0),
                releaseActions);

            Assert.Equal(SyncGroupPhase.Synced, group.Phase);
            Assert.Equal(2, releaseActions.Count(a => a.Kind == SyncActionKind.Unpause));
        }
    }

    [Fact]
    public void LeaderOnlyMode_40Repetitions_SnapsBackUnauthorizedFollowers_WhileMirroringLeader()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration { AnyoneCanControlPlayback = false };
        var now = new DateTimeOffset(2026, 12, 27, 23, 0, 0, TimeSpan.Zero);
        var (group, members) = CreateMultiMemberGroup(now, Sec(120), count: 3);
        var leader = members[0];
        var follower1 = members[1];
        var follower2 = members[2];

        for (var rep = 0; rep < 40; rep++)
        {
            now = now.AddSeconds(6);
            var expectedPos = group.EstimateGroupPositionTicks(now);

            // Unauthorized follower tries to pause while group is playing -> rejected & snapped back to playing!
            var followerAttempt = new List<SyncAction>();
            var offender = rep % 2 == 0 ? follower1 : follower2;
            engine.EvaluatePlaybackReport(group, offender, Snap(offender, expectedPos, isPaused: true, now), config, now, followerAttempt);

            Assert.False(group.GroupIsPaused);
            Assert.Contains(followerAttempt, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == offender.SessionId);
            Assert.DoesNotContain(followerAttempt, a => a.TargetSessionId == leader.SessionId);

            // Leader legitimately pauses 6s later -> mirrored to all followers!
            now = now.AddSeconds(6);
            var pausePos = group.EstimateGroupPositionTicks(now);
            var leaderPause = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, leader, Snap(leader, pausePos, isPaused: true, now), config, now, leaderPause);
            Assert.True(group.GroupIsPaused);
            Assert.Equal(2, leaderPause.Count(a => a.Kind == SyncActionKind.Pause));

            // Unauthorized follower tries to unpause while group is paused -> rejected & snapped back to paused!
            now = now.AddSeconds(6);
            var followerUnpause = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, offender, Snap(offender, pausePos, isPaused: false, now), config, now, followerUnpause);
            Assert.True(group.GroupIsPaused);
            Assert.Contains(followerUnpause, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == offender.SessionId);

            // Leader legitimately unpauses -> mirrored to all followers!
            now = now.AddSeconds(1);
            var leaderResume = new List<SyncAction>();
            engine.EvaluatePlaybackReport(group, leader, Snap(leader, pausePos, isPaused: false, now), config, now, leaderResume);
            Assert.False(group.GroupIsPaused);
            Assert.Equal(2, leaderResume.Count(a => a.Kind == SyncActionKind.Unpause));
        }
    }

    [Theory]
    [InlineData(-50000000L, "0:00")]
    [InlineData(0L, "0:00")]
    [InlineData(90000000L, "0:09")]
    [InlineData(650000000L, "1:05")]
    [InlineData(36610000000L, "1:01:01")]
    [InlineData(73840000000L, "2:03:04")]
    public void FormatTimestamp_AndInterpolationCap_HandleEdgeCasesAccurately(long ticks, string expected)
    {
        Assert.Equal(expected, SyncDecisionEngine.FormatTimestamp(ticks));

        var t0 = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var p = new ParticipantState
        {
            SessionId = "s1",
            UserId = UserA,
            UserName = "Michael",
            ClientName = "Jellyfin Android TV",
            DeviceName = "Onn 4K Pro",
            DeviceId = "d1",
            LastReportedPositionTicks = Sec(100),
            LastReportUtc = t0,
            LastSessionCheckInUtc = t0,
            IsPaused = false,
        };

        Assert.True(p.IsAndroidTv);

        // Check 50 stale-duration steps confirming interpolation caps cleanly at +15s
        for (var elapsedSec = 0; elapsedSec <= 50; elapsedSec++)
        {
            var est = p.EstimatePositionTicks(t0.AddSeconds(elapsedSec));
            var expectedEst = Sec(100 + Math.Min(elapsedSec, 15));
            Assert.Equal(expectedEst, est);
        }
    }
}
