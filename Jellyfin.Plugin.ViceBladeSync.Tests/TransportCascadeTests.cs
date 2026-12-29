using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.ViceBladeSync.Configuration;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using Xunit;

namespace Jellyfin.Plugin.ViceBladeSync.Tests;

/// <summary>
/// Verifies the "last initiator wins" transport contract documented in ARCHITECTURE.md.
/// </summary>
public class TransportCascadeTests
{
    private static readonly Guid MovieId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static long Sec(double s) => (long)(s * TimeSpan.TicksPerSecond);

    private static (SyncGroup Group, ParticipantState Chrome, ParticipantState Tv) CreateRoom(DateTimeOffset t0, long pos)
    {
        var group = new SyncGroup
        {
            ItemId = MovieId,
            ItemName = "SNW",
            LeaderSessionId = "chrome",
            Phase = SyncGroupPhase.Synced,
            BarrierTargetTicks = pos,
            BarrierStartedUtc = t0,
        };
        group.SetAnchor(pos, isPaused: false, t0);

        ParticipantState Make(string sid, string device) => new()
        {
            SessionId = sid,
            UserId = UserA,
            UserName = "Mcollard",
            ClientName = "Jellyfin Web",
            DeviceName = device,
            DeviceId = sid,
            LastReportedPositionTicks = pos,
            LastReportUtc = t0,
            LastSessionCheckInUtc = t0,
            BarrierReady = true,
        };

        var chrome = Make("chrome", "Chrome");
        var tv = Make("tv", "LG Smart TV");
        group.Participants[chrome.SessionId] = chrome;
        group.Participants[tv.SessionId] = tv;
        return (group, chrome, tv);
    }

    private static SessionSnapshot Snap(ParticipantState p, long pos, bool paused, DateTimeOffset now) =>
        new(p.SessionId, p.UserId, p.UserName, p.ClientName, p.DeviceName, p.DeviceId, true, MovieId, "SNW", pos, paused, now);

    [Fact]
    public void UserPause_ShortlyAfterBarrierRelease_StillCascadesToPeer()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var (group, chrome, tv) = CreateRoom(t0, Sec(100));

        // Plugin just issued Unpause to both (barrier release) -> suppression expecting playing.
        chrome.Suppression = SyncDecisionEngine.CreateSuppression(false, null, config, t0);
        tv.Suppression = SyncDecisionEngine.CreateSuppression(false, null, config, t0);

        // 3s later (inside the 5s suppression window) the user pauses Chrome.
        var t = t0.AddSeconds(3);
        var actions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, chrome, Snap(chrome, Sec(103), true, t), config, t, actions);

        Assert.True(group.GroupIsPaused);
        Assert.Contains(actions, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == "tv");
    }

    [Fact]
    public void UserPlay_AfterPause_CascadesAndRealignsTenSecondDriftedPeer()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var (group, chrome, tv) = CreateRoom(t0, Sec(96));

        // Chrome at 1:36, TV at 1:46 and the room is paused by the user on the TV.
        tv.LastReportedPositionTicks = Sec(106);
        var t = t0.AddSeconds(1);
        var pause = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, tv, Snap(tv, Sec(106), true, t), config, t, pause);
        Assert.Contains(pause, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "chrome" && a.PositionTicks == Sec(106));
        Assert.Contains(pause, a => a.Kind == SyncActionKind.Pause && a.TargetSessionId == "chrome");

        // Chrome confirms paused, then the user presses play on Chrome 5s later.
        var tc = t.AddSeconds(0.5);
        engine.EvaluatePlaybackReport(group, chrome, Snap(chrome, Sec(106), true, tc), config, tc, new List<SyncAction>());
        var tp = t.AddSeconds(5);
        var play = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, chrome, Snap(chrome, Sec(106), false, tp), config, tp, play);

        Assert.False(group.GroupIsPaused);
        Assert.Contains(play, a => a.Kind == SyncActionKind.Unpause && a.TargetSessionId == "tv");
    }

    [Fact]
    public void LaggardTenSecondsBehind_IsCorrectedOnNextHeartbeat()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var (group, chrome, _) = CreateRoom(t0, Sec(100));

        // 10s later the group is at 110s but Chrome reports 100s (it never advanced / started late).
        var t = t0.AddSeconds(10);
        var actions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, chrome, Snap(chrome, Sec(100), false, t), config, t, actions);

        var seek = Assert.Single(actions, a => a.Kind == SyncActionKind.Seek);
        Assert.Equal("chrome", seek.TargetSessionId);
        Assert.Equal(Sec(110), seek.PositionTicks);
    }

    [Fact]
    public void UserSeek_CascadesToAllPeers()
    {
        var engine = new SyncDecisionEngine();
        var config = new PluginConfiguration();
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var (group, chrome, _) = CreateRoom(t0, Sec(100));

        var t = t0.AddSeconds(10);
        var actions = new List<SyncAction>();
        engine.EvaluatePlaybackReport(group, chrome, Snap(chrome, Sec(500), false, t), config, t, actions);

        Assert.Contains(actions, a => a.Kind == SyncActionKind.Seek && a.TargetSessionId == "tv" && a.PositionTicks == Sec(500));
        Assert.Equal(Sec(500), group.AnchorPositionTicks);
    }
}
