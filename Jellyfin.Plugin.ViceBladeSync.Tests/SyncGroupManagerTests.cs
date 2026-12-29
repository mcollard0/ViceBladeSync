using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ViceBladeSync.Configuration;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ViceBladeSync.Tests;

public sealed class SyncGroupManagerTests
{
    private static readonly Guid UserMcollard = Guid.Parse("ff443b55-847f-47bb-8e7e-b7207399bc83");
    private static readonly Guid GremlinsId = Guid.Parse("9e062b65-70b8-72ec-bf45-b76272654540");

    private const string ChromeDeviceId =
        "TW96aWxsYS81LjAgKFgxMTsgTGludXggeDg2XzY0KSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvMTUzLjAuMC4wIFNhZmFyaS81MzcuMzZ8MTc5MTY1OTM2MDkyNQ11";

    private const string LgTv2UnifiedDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5NzcyMjU5MjcyNg11";

    private const string LgTv1StoredWsDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5Nzc4NzE5MzY3MA11";

    private const string LgTv1HttpPlaybackDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5Nzc4NzI5MTkwOQ11";

    private sealed record DispatchedCommand(SyncAction Action, string ResolvedTransportSessionId);

    private static (SyncGroupManager Manager, List<RawSessionDescriptor> LiveRaw, List<DispatchedCommand> Dispatched, PluginConfiguration Config)
        CreateHarness()
    {
        var liveRaw = new List<RawSessionDescriptor>();
        var dispatched = new List<DispatchedCommand>();
        var config = new PluginConfiguration
        {
            EnableSync = true,
            EnableAutoSyncWithinOneMinute = true,
            AutoSyncMaxPositionDeltaSeconds = 300,
            AllowSameUserMultiDeviceSync = true,
            AnyoneCanControlPlayback = true,
            EnablePreRollBumper = false,
            EnableToastNotifications = true,
            NotifyOnTransportEvents = false,
            BarrierTimeoutSeconds = 12,
        };

        var manager = SyncGroupManager.CreateForTesting(
            rawSessionsProvider: () => liveRaw.ToList(),
            actionExecutor: (action, commandSessionId, _) =>
            {
                lock (dispatched)
                {
                    dispatched.Add(new DispatchedCommand(action with { DelayMs = 0 }, commandSessionId));
                }

                return Task.CompletedTask;
            },
            configProvider: () => config,
            engine: new SyncDecisionEngine(),
            logger: NullLogger<SyncGroupManager>.Instance);

        return (manager, liveRaw, dispatched, config);
    }

    private static List<RawSessionDescriptor> BuildThreeGremlinsRawSessions(
        DateTimeOffset nowUtc,
        long posTicks,
        bool includeLgTv1Ws = true,
        bool isPaused = false)
    {
        var list = new List<RawSessionDescriptor>
        {
            new(
                SessionId: "f2e3a3630b8217e50e13a2fd74d310b1",
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: "Chrome",
                DeviceId: ChromeDeviceId,
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: GremlinsId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: posTicks,
                IsPaused: isPaused,
                LastActivityUtc: nowUtc,
                LastPlaybackCheckInUtc: nowUtc),
            new(
                SessionId: "19370cae6d6900fccd5d1bc21a2cbfd2",
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: "LG Smart TV",
                DeviceId: LgTv2UnifiedDeviceId,
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: GremlinsId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: posTicks,
                IsPaused: isPaused,
                LastActivityUtc: nowUtc,
                LastPlaybackCheckInUtc: nowUtc),
            new(
                SessionId: "2f47a525982d64f7f179b514dbb85f89",
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: "LG Smart TV",
                DeviceId: LgTv1HttpPlaybackDeviceId,
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: false,
                HasActiveController: false,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: GremlinsId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: posTicks,
                IsPaused: isPaused,
                LastActivityUtc: nowUtc,
                LastPlaybackCheckInUtc: nowUtc),
        };

        if (includeLgTv1Ws)
        {
            list.Add(new RawSessionDescriptor(
                SessionId: "0f4c5e007c4ba2464e1323a5a7b8e206",
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin for WebOS",
                DeviceName: "LG Smart TV",
                DeviceId: LgTv1StoredWsDeviceId,
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: false,
                HasActiveController: true,
                HasExplicitCapabilities: false,
                CapabilitiesSupportMediaControl: false,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: nowUtc,
                LastPlaybackCheckInUtc: nowUtc));
        }

        return list;
    }

    private static SessionSnapshot MakeReport(
        string sessionId,
        string deviceName,
        long posTicks,
        bool isPaused,
        DateTimeOffset nowUtc,
        bool supportsMediaControl = true) =>
        new(
            SessionId: sessionId,
            UserId: UserMcollard,
            UserName: "Mcollard",
            ClientName: "Jellyfin Web",
            DeviceName: deviceName,
            DeviceId: "dev",
            SupportsMediaControl: supportsMediaControl,
            NowPlayingItemId: GremlinsId,
            NowPlayingItemName: "Gremlins",
            PositionTicks: posTicks,
            IsPaused: isPaused,
            LastPlaybackCheckInUtc: nowUtc);

    [Fact]
    public async Task ThreeDeviceAutoSync_RoutesOutboundCommandsThroughBridgedWebOsTransport()
    {
        var (manager, liveRaw, dispatched, _) = CreateHarness();
        var t0 = new DateTimeOffset(2026, 12, 27, 18, 52, 0, TimeSpan.Zero);
        var twoHours = TimeSpan.FromHours(2).Ticks;

        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0, twoHours));

        // Split WebOS TV #1 reports progress with raw SupportsMediaControl = false;
        // SyncGroupManager must bridge it to 0f4c5e00... and form a 3-device group immediately!
        var splitReport = MakeReport(
            "2f47a525982d64f7f179b514dbb85f89",
            "LG Smart TV",
            twoHours,
            isPaused: false,
            nowUtc: t0,
            supportsMediaControl: false);

        await manager.HandlePlaybackEventAsync(splitReport, isStartEvent: false, t0, CancellationToken.None);

        var statusJson = JsonSerializer.Serialize(manager.GetStatusDto(t0));
        using var doc = JsonDocument.Parse(statusJson);
        var groups = doc.RootElement.GetProperty("activeGroups");
        Assert.Equal(1, groups.GetArrayLength());

        var participants = groups[0].GetProperty("participants");
        Assert.Equal(3, participants.GetArrayLength());

        // Verify all commands aimed at split session 2f47a525... routed to WebSocket session 0f4c5e00...
        List<DispatchedCommand> snapshot;
        lock (dispatched)
        {
            snapshot = dispatched.ToList();
        }

        var splitCommands = snapshot.Where(c => c.Action.TargetSessionId == "2f47a525982d64f7f179b514dbb85f89").ToList();
        Assert.NotEmpty(splitCommands);
        Assert.All(splitCommands, c => Assert.Equal("0f4c5e007c4ba2464e1323a5a7b8e206", c.ResolvedTransportSessionId));
    }

    [Fact]
    public async Task OperatorControls_PauseResumeRelativeSeekAbsoluteSeekAndReSync_CoordinateAllThreeDevicesWithoutEcho()
    {
        var (manager, liveRaw, dispatched, _) = CreateHarness();
        var t0 = new DateTimeOffset(2026, 12, 27, 18, 52, 0, TimeSpan.Zero);
        var twoHours = TimeSpan.FromHours(2).Ticks;

        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0, twoHours));
        await manager.HandlePlaybackEventAsync(
            MakeReport("f2e3a3630b8217e50e13a2fd74d310b1", "Chrome", twoHours, isPaused: false, t0),
            isStartEvent: false,
            t0,
            CancellationToken.None);

        // Complete initial barrier alignment across all 3 devices
        var t1 = t0.AddSeconds(1);
        foreach (var sid in new[]
        {
            "f2e3a3630b8217e50e13a2fd74d310b1",
            "19370cae6d6900fccd5d1bc21a2cbfd2",
            "2f47a525982d64f7f179b514dbb85f89",
        })
        {
            await manager.HandlePlaybackEventAsync(
                MakeReport(sid, "Device", twoHours, isPaused: true, t1, supportsMediaControl: sid != "2f47a525982d64f7f179b514dbb85f89"),
                isStartEvent: false,
                t1,
                CancellationToken.None);
        }

        string groupId;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t1))))
        {
            var g = doc.RootElement.GetProperty("activeGroups")[0];
            groupId = g.GetProperty("groupId").GetString()!;
            Assert.Equal("Synced", g.GetProperty("phase").GetString());
            Assert.False(g.GetProperty("isPaused").GetBoolean());
        }

        // 1. Operator Pause Room
        lock (dispatched)
        {
            dispatched.Clear();
        }

        var t2 = t1.AddSeconds(10);
        await manager.ControlGroupAtAsync(groupId, GroupControlCommand.Pause, null, null, t2, CancellationToken.None);

        lock (dispatched)
        {
            Assert.Equal(3, dispatched.Count(c => c.Action.Kind == SyncActionKind.Pause));
            Assert.Contains(dispatched, c =>
                c.Action.Kind == SyncActionKind.Pause
                && c.Action.TargetSessionId == "2f47a525982d64f7f179b514dbb85f89"
                && c.ResolvedTransportSessionId == "0f4c5e007c4ba2464e1323a5a7b8e206");
        }

        // Stale unpaused in-flight report from TV #2 right after Pause Room must be absorbed by suppression (0 echo actions)
        lock (dispatched)
        {
            dispatched.Clear();
        }

        await manager.HandlePlaybackEventAsync(
            MakeReport("19370cae6d6900fccd5d1bc21a2cbfd2", "LG Smart TV", twoHours + TimeSpan.FromSeconds(10).Ticks, isPaused: false, t2.AddMilliseconds(300)),
            isStartEvent: false,
            t2.AddMilliseconds(300),
            CancellationToken.None);

        lock (dispatched)
        {
            Assert.Empty(dispatched);
        }

        // 2. Operator Resume Room
        var t3 = t2.AddSeconds(5);
        await manager.ControlGroupAtAsync(groupId, GroupControlCommand.Resume, null, null, t3, CancellationToken.None);
        lock (dispatched)
        {
            Assert.Equal(3, dispatched.Count(c => c.Action.Kind == SyncActionKind.Unpause));
            dispatched.Clear();
        }

        // 3. Operator Relative Seek (-30s)
        var t4 = t3.AddSeconds(10);
        var newTarget = await manager.ControlGroupAtAsync(
            groupId,
            GroupControlCommand.Seek,
            positionTicks: null,
            deltaTicks: -TimeSpan.FromSeconds(30).Ticks,
            nowUtc: t4,
            cancellationToken: CancellationToken.None);

        Assert.Equal(twoHours - TimeSpan.FromSeconds(10).Ticks, newTarget);
        lock (dispatched)
        {
            Assert.Equal(3, dispatched.Count(c => c.Action.Kind == SyncActionKind.Seek && c.Action.PositionTicks == newTarget));
            dispatched.Clear();
        }

        // 4. Operator Re-Sync All transitions room into BarrierAligning
        var t5 = t4.AddSeconds(5);
        await manager.ControlGroupAtAsync(groupId, GroupControlCommand.ReSync, null, null, t5, CancellationToken.None);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t5))))
        {
            var g = doc.RootElement.GetProperty("activeGroups")[0];
            Assert.Equal("BarrierAligning", g.GetProperty("phase").GetString());
        }
    }

    [Fact]
    public async Task SplitWebOsSession_TransientVsPermanentWebSocketLossWhilePaused_RespectsGraceAndDetachesCleanly()
    {
        var (manager, liveRaw, dispatched, _) = CreateHarness();
        var t0 = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero);
        var pos = TimeSpan.FromHours(2).Ticks;

        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0, pos, includeLgTv1Ws: true, isPaused: true));
        await manager.HandlePlaybackEventAsync(
            MakeReport("f2e3a3630b8217e50e13a2fd74d310b1", "Chrome", pos, isPaused: true, t0),
            isStartEvent: false,
            t0,
            CancellationToken.None);

        // Pause the room so GroupIsPaused == true (where the old 45s check was skipped!)
        string groupId;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t0))))
        {
            groupId = doc.RootElement.GetProperty("activeGroups")[0].GetProperty("groupId").GetString()!;
        }

        await manager.ControlGroupAtAsync(groupId, GroupControlCommand.Pause, pos, null, t0.AddSeconds(1), CancellationToken.None);

        // Simulate transient 4-second WebSocket loss on LG TV #1 (< 10s grace period)
        liveRaw.Clear();
        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0.AddSeconds(2), pos, includeLgTv1Ws: false, isPaused: true));
        await manager.RunWatchdogTickAsync(t0.AddSeconds(2), CancellationToken.None);
        await manager.RunWatchdogTickAsync(t0.AddSeconds(6), CancellationToken.None);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t0.AddSeconds(6)))))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("activeGroups")[0].GetProperty("participants").GetArrayLength());
        }

        // WebSocket reconnects at t+7s -> grace timer resets!
        liveRaw.Clear();
        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0.AddSeconds(7), pos, includeLgTv1Ws: true, isPaused: true));
        await manager.RunWatchdogTickAsync(t0.AddSeconds(7), CancellationToken.None);

        // Now LG TV #1 powers off permanently at t+10s while room is STILL paused
        liveRaw.Clear();
        liveRaw.AddRange(BuildThreeGremlinsRawSessions(t0.AddSeconds(10), pos, includeLgTv1Ws: false, isPaused: true));
        await manager.RunWatchdogTickAsync(t0.AddSeconds(10), CancellationToken.None);
        await manager.RunWatchdogTickAsync(t0.AddSeconds(15), CancellationToken.None);

        // At t+15s (5s elapsed < 10s grace), still 3 participants
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t0.AddSeconds(15)))))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("activeGroups")[0].GetProperty("participants").GetArrayLength());
        }

        lock (dispatched)
        {
            dispatched.Clear();
        }

        // At t+21s (11s elapsed >= 10s grace), LG TV #1 is detached cleanly and 2 survivors receive dropout toasts!
        await manager.RunWatchdogTickAsync(t0.AddSeconds(21), CancellationToken.None);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t0.AddSeconds(21)))))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("activeGroups")[0].GetProperty("participants").GetArrayLength());
        }

        lock (dispatched)
        {
            Assert.Equal(2, dispatched.Count(c => c.Action.Kind == SyncActionKind.Toast));
        }
    }

    [Fact]
    public async Task LaunchTogether_UnresponsiveThirdDevice_PrunesDanglingGroupMappingAfterBarrierTimeout()
    {
        var (manager, liveRaw, _, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        var now = DateTimeOffset.UtcNow;

        // 3 idle controllable devices
        foreach (var (sid, name) in new[]
        {
            ("sess-1", "Chrome"),
            ("sess-2", "LG Smart TV"),
            ("sess-3-asleep", "Bedroom TV"),
        })
        {
            liveRaw.Add(new RawSessionDescriptor(
                SessionId: sid,
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: name,
                DeviceId: sid + "-dev",
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: now,
                LastPlaybackCheckInUtc: now));
        }

        var targetTicks = TimeSpan.FromHours(2).Ticks;
        var groupId = await manager.LaunchTogetherAsync(
            GremlinsId,
            new[] { "sess-1", "sess-2", "sess-3-asleep" },
            targetTicks,
            CancellationToken.None);

        // Only sess-1 and sess-2 start playing; sess-3-asleep never responds
        liveRaw[0] = liveRaw[0] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = targetTicks, IsPaused = true };
        liveRaw[1] = liveRaw[1] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = targetTicks, IsPaused = true };

        await manager.HandlePlaybackEventAsync(MakeReport("sess-1", "Chrome", targetTicks, isPaused: true, now.AddSeconds(1)), true, now.AddSeconds(1), CancellationToken.None);
        await manager.HandlePlaybackEventAsync(MakeReport("sess-2", "LG Smart TV", targetTicks, isPaused: true, now.AddSeconds(1)), true, now.AddSeconds(1), CancellationToken.None);

        // Advance watchdog past 6s barrier timeout
        var afterTimeout = now.AddSeconds(8);
        await manager.RunWatchdogTickAsync(afterTimeout, CancellationToken.None);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(afterTimeout)));
        var group = doc.RootElement.GetProperty("activeGroups")[0];
        Assert.Equal(groupId, group.GetProperty("groupId").GetString());
        Assert.Equal("Synced", group.GetProperty("phase").GetString());
        Assert.Equal(2, group.GetProperty("participants").GetArrayLength());

        // Critical regression check: sess-3-asleep must NOT have a dangling activeGroupId in controllableSessions!
        var sessions = doc.RootElement.GetProperty("controllableSessions").EnumerateArray().ToList();
        var asleepDto = sessions.Single(s => s.GetProperty("sessionId").GetString() == "sess-3-asleep");
        Assert.Equal(JsonValueKind.Null, asleepDto.GetProperty("activeGroupId").ValueKind);
    }

    [Fact]
    public async Task JoinExistingGroup_AlreadyPlayingSameMovie_AlignsViaBarrierWithoutPlayMediaRestart()
    {
        var (manager, liveRaw, dispatched, _) = CreateHarness();
        var now = DateTimeOffset.UtcNow;
        var pos = TimeSpan.FromHours(2).Ticks;

        // First 2 devices form a group
        var allThree = BuildThreeGremlinsRawSessions(now, pos);
        liveRaw.AddRange(allThree.Take(2));
        await manager.HandlePlaybackEventAsync(
            MakeReport("f2e3a3630b8217e50e13a2fd74d310b1", "Chrome", pos, isPaused: false, now),
            isStartEvent: false,
            now,
            CancellationToken.None);

        string groupId;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(now))))
        {
            groupId = doc.RootElement.GetProperty("activeGroups")[0].GetProperty("groupId").GetString()!;
        }

        // Now add 3rd device (already playing Gremlins 10 minutes earlier, outside Auto-Sync window) and click Join Active Room
        liveRaw.Clear();
        liveRaw.AddRange(allThree.Take(2));
        liveRaw.Add(allThree[2] with { PositionTicks = pos - TimeSpan.FromMinutes(10).Ticks });
        liveRaw.Add(allThree[3]);

        lock (dispatched)
        {
            dispatched.Clear();
        }

        await manager.JoinExistingGroupAsync(groupId, "2f47a525982d64f7f179b514dbb85f89", CancellationToken.None);

        lock (dispatched)
        {
            // Must NOT send PlayMedia (which restarts the video player); must align via Seek + Pause instead!
            Assert.DoesNotContain(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Contains(dispatched, c =>
                c.Action.Kind == SyncActionKind.Seek
                && c.Action.TargetSessionId == "2f47a525982d64f7f179b514dbb85f89"
                && c.ResolvedTransportSessionId == "0f4c5e007c4ba2464e1323a5a7b8e206");
        }
    }

    [Fact]
    public async Task LaunchTogether_UnfocusedChromeTab_ResendsStartAtUpdatedGroupTimeForJustThatDeviceOnFirstTimeIndex()
    {
        var (manager, liveRaw, dispatched, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        config.EnableAutoSyncWithinOneMinute = false; // Prove watch works independently of Auto-Sync and beyond 60s!

        var t0 = new DateTimeOffset(2026, 12, 28, 16, 0, 0, TimeSpan.Zero);
        var startTicks = TimeSpan.FromHours(2).Ticks;

        foreach (var (sid, name) in new[]
        {
            ("sess-tv-1", "LG Smart TV 1"),
            ("sess-tv-2", "LG Smart TV 2"),
            ("sess-chrome-bg", "Google Chrome Tab"),
        })
        {
            liveRaw.Add(new RawSessionDescriptor(
                SessionId: sid,
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: name,
                DeviceId: sid + "-dev",
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: t0,
                LastPlaybackCheckInUtc: t0));
        }

        var groupId = await manager.LaunchTogetherAtAsync(
            GremlinsId,
            new[] { "sess-tv-1", "sess-tv-2", "sess-chrome-bg" },
            startTicks,
            t0,
            CancellationToken.None);

        // Both TVs respond promptly at t0+1s; unfocused Chrome tab does not process PlayNow while unfocused.
        var t1 = t0.AddSeconds(1);
        liveRaw[0] = liveRaw[0] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = true, LastPlaybackCheckInUtc = t1 };
        liveRaw[1] = liveRaw[1] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = true, LastPlaybackCheckInUtc = t1 };

        await manager.HandlePlaybackEventAsync(MakeReport("sess-tv-1", "LG Smart TV 1", startTicks, isPaused: true, t1), true, t1, CancellationToken.None);
        await manager.HandlePlaybackEventAsync(MakeReport("sess-tv-2", "LG Smart TV 2", startTicks, isPaused: true, t1), true, t1, CancellationToken.None);

        // Barrier releases at t0+7s (past 6s timeout); TVs begin playing smoothly from 2:00:00.
        var tRelease = t0.AddSeconds(7);
        await manager.RunWatchdogTickAsync(tRelease, CancellationToken.None);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(tRelease))))
        {
            var sessions = doc.RootElement.GetProperty("controllableSessions").EnumerateArray().ToList();
            var bgTab = sessions.Single(s => s.GetProperty("sessionId").GetString() == "sess-chrome-bg");
            Assert.Equal(JsonValueKind.Null, bgTab.GetProperty("activeGroupId").ValueKind);
            Assert.Equal(groupId, bgTab.GetProperty("watchingGroupId").GetString());
        }

        // Advance 90 seconds of smooth TV playback to 2:01:30
        var tFocus = tRelease.AddSeconds(90);
        var expectedUpdatedTicks = startTicks + TimeSpan.FromSeconds(90).Ticks;
        liveRaw[0] = liveRaw[0] with { PositionTicks = expectedUpdatedTicks, IsPaused = false, LastPlaybackCheckInUtc = tFocus };
        liveRaw[1] = liveRaw[1] with { PositionTicks = expectedUpdatedTicks, IsPaused = false, LastPlaybackCheckInUtc = tFocus };

        lock (dispatched)
        {
            dispatched.Clear();
        }

        // 1. User focuses Chrome tab at tFocus: suppose bare PlaybackStart without PositionTicks arrives first -> must wait for time index!
        var bareStartReport = MakeReport("sess-chrome-bg", "Google Chrome Tab", 0, isPaused: false, tFocus) with { PositionTicks = null };
        await manager.HandlePlaybackEventAsync(bareStartReport, isStartEvent: true, tFocus, CancellationToken.None);
        lock (dispatched)
        {
            Assert.Empty(dispatched);
        }

        // 2. Chrome tab emits its FIRST play time index notification (stale 2:00:00 from original queued PlayNow)!
        liveRaw[2] = liveRaw[2] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = false, LastPlaybackCheckInUtc = tFocus };
        await manager.HandlePlaybackEventAsync(
            MakeReport("sess-chrome-bg", "Google Chrome Tab", startTicks, isPaused: false, tFocus),
            isStartEvent: false,
            tFocus,
            CancellationToken.None);

        lock (dispatched)
        {
            // Must re-send PlayMedia at the new updated group timestamp (2:01:30) ONLY to sess-chrome-bg!
            var playCmd = Assert.Single(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Equal("sess-chrome-bg", playCmd.Action.TargetSessionId);
            Assert.Equal(expectedUpdatedTicks, playCmd.Action.PositionTicks);

            // Neither TV may be paused, restarted, or rewound!
            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId == "sess-tv-1");
            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId == "sess-tv-2");
            dispatched.Clear();
        }

        // 3. Chrome tears down the old 2:00:00 player (emitting PlaybackStopped) before starting 2:01:30 -> must NOT detach!
        await manager.HandlePlaybackStoppedOrEndedAsync("sess-chrome-bg", GremlinsId, "stopped playback", tFocus.AddMilliseconds(350), CancellationToken.None);
        lock (dispatched)
        {
            Assert.Empty(dispatched);
        }

        // 4. Chrome's restarted stream reports converged time index (with -0.8s keyframe snap) -> watch satisfied, 0 duplicate restarts!
        var tConverged = tFocus.AddSeconds(1);
        var snappedConvergedTicks = expectedUpdatedTicks + TimeSpan.FromSeconds(1).Ticks - TimeSpan.FromMilliseconds(800).Ticks;
        liveRaw[2] = liveRaw[2] with { PositionTicks = snappedConvergedTicks, IsPaused = false, LastPlaybackCheckInUtc = tConverged };
        await manager.HandlePlaybackEventAsync(
            MakeReport("sess-chrome-bg", "Google Chrome Tab", snappedConvergedTicks, isPaused: false, tConverged),
            isStartEvent: false,
            tConverged,
            CancellationToken.None);

        lock (dispatched)
        {
            Assert.Empty(dispatched);
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(tConverged))))
        {
            var g = doc.RootElement.GetProperty("activeGroups")[0];
            Assert.Equal(3, g.GetProperty("participants").GetArrayLength());
            Assert.Empty(g.GetProperty("pendingWatchSessionIds").EnumerateArray());

            var sessions = doc.RootElement.GetProperty("controllableSessions").EnumerateArray().ToList();
            var bgTab = sessions.Single(s => s.GetProperty("sessionId").GetString() == "sess-chrome-bg");
            Assert.Equal(groupId, bgTab.GetProperty("activeGroupId").GetString());
            Assert.Equal(JsonValueKind.Null, bgTab.GetProperty("watchingGroupId").ValueKind);
        }
    }

    [Fact]
    public async Task LaunchTogether_TwoDevicePairWithUnfocusedTab_KeepsSoloActiveViewerWatchedAndCatchesUpOnFocus()
    {
        var (manager, liveRaw, dispatched, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        var t0 = new DateTimeOffset(2026, 12, 28, 17, 0, 0, TimeSpan.Zero);

        foreach (var (sid, name) in new[]
        {
            ("sess-chrome-unfocused", "Chrome Background Tab"),
            ("sess-livingroom-tv", "Living Room TV"),
        })
        {
            liveRaw.Add(new RawSessionDescriptor(
                SessionId: sid,
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: name,
                DeviceId: sid + "-dev",
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: t0,
                LastPlaybackCheckInUtc: t0));
        }

        // Note: unfocused tab is listed FIRST (initial LeaderSessionId candidate) to verify leader handoff too!
        await manager.LaunchTogetherAtAsync(
            GremlinsId,
            new[] { "sess-chrome-unfocused", "sess-livingroom-tv" },
            startPositionTicks: 0L,
            nowUtc: t0,
            cancellationToken: CancellationToken.None);

        // TV starts at 0:00 at t0+1s
        var t1 = t0.AddSeconds(1);
        liveRaw[1] = liveRaw[1] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = 0L, IsPaused = true, LastPlaybackCheckInUtc = t1 };
        await manager.HandlePlaybackEventAsync(MakeReport("sess-livingroom-tv", "Living Room TV", 0L, isPaused: true, t1), true, t1, CancellationToken.None);

        // Barrier releases solo TV at t0+7s while keeping watch alive for sess-chrome-unfocused
        var tRelease = t0.AddSeconds(7);
        await manager.RunWatchdogTickAsync(tRelease, CancellationToken.None);

        // Run several watchdog ticks over 35 seconds of TV playback -> solo group must NOT dissolve while watch is active!
        for (var s = 5; s <= 35; s += 10)
        {
            var tickTime = tRelease.AddSeconds(s);
            liveRaw[1] = liveRaw[1] with { PositionTicks = TimeSpan.FromSeconds(s).Ticks, IsPaused = false, LastPlaybackCheckInUtc = tickTime };
            await manager.RunWatchdogTickAsync(tickTime, CancellationToken.None);
        }

        // At tRelease+40s (TV is at 0:40), user focuses Chrome tab which starts at stale 0:00
        var tFocus = tRelease.AddSeconds(40);
        var expectedTicks = TimeSpan.FromSeconds(40).Ticks;
        liveRaw[0] = liveRaw[0] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = 0L, IsPaused = false, LastPlaybackCheckInUtc = tFocus };
        liveRaw[1] = liveRaw[1] with { PositionTicks = expectedTicks, IsPaused = false, LastPlaybackCheckInUtc = tFocus };

        lock (dispatched)
        {
            dispatched.Clear();
        }

        await manager.HandlePlaybackEventAsync(
            MakeReport("sess-chrome-unfocused", "Chrome Background Tab", 0L, isPaused: false, tFocus),
            isStartEvent: true,
            tFocus,
            CancellationToken.None);

        lock (dispatched)
        {
            var resend = Assert.Single(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Equal("sess-chrome-unfocused", resend.Action.TargetSessionId);
            Assert.Equal(expectedTicks, resend.Action.PositionTicks);
            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId == "sess-livingroom-tv");
        }
    }

    [Fact]
    public async Task LaunchTogether_AllInvitedTabsUnfocused_HoldsStartAnchorUntilFirstTabFocusesThenCatchesUpSecondTab()
    {
        var (manager, liveRaw, dispatched, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        var t0 = new DateTimeOffset(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
        var startTicks = TimeSpan.FromMinutes(15).Ticks;

        foreach (var sid in new[] { "tab-1", "tab-2" })
        {
            liveRaw.Add(new RawSessionDescriptor(
                SessionId: sid,
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: sid,
                DeviceId: sid + "-dev",
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: t0,
                LastPlaybackCheckInUtc: t0));
        }

        await manager.LaunchTogetherAtAsync(GremlinsId, new[] { "tab-1", "tab-2" }, startTicks, t0, CancellationToken.None);

        // User stays on QuickSync tab for 25s (past 6s barrier timeout); neither tab has started yet
        await manager.RunWatchdogTickAsync(t0.AddSeconds(8), CancellationToken.None);
        await manager.RunWatchdogTickAsync(t0.AddSeconds(20), CancellationToken.None);

        lock (dispatched)
        {
            dispatched.Clear();
        }

        // At t0+25s, user focuses tab-1 -> starts right at 15:00 (must NOT restart tab-1, and clock starts advancing from 15:00 now!)
        var tTab1 = t0.AddSeconds(25);
        liveRaw[0] = liveRaw[0] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = false, LastPlaybackCheckInUtc = tTab1 };
        await manager.HandlePlaybackEventAsync(MakeReport("tab-1", "tab-1", startTicks, isPaused: false, tTab1), true, tTab1, CancellationToken.None);

        lock (dispatched)
        {
            Assert.DoesNotContain(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
        }

        // 14 seconds later (t0+39s, tab-1 is now at 15:14), user focuses tab-2 (which starts at stale 15:00)
        var tTab2 = tTab1.AddSeconds(14);
        var expectedTab2Ticks = startTicks + TimeSpan.FromSeconds(14).Ticks;
        liveRaw[0] = liveRaw[0] with { PositionTicks = expectedTab2Ticks, IsPaused = false, LastPlaybackCheckInUtc = tTab2 };
        liveRaw[1] = liveRaw[1] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = false, LastPlaybackCheckInUtc = tTab2 };

        await manager.HandlePlaybackEventAsync(MakeReport("tab-2", "tab-2", startTicks, isPaused: false, tTab2), true, tTab2, CancellationToken.None);

        lock (dispatched)
        {
            var resend = Assert.Single(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Equal("tab-2", resend.Action.TargetSessionId);
            Assert.Equal(expectedTab2Ticks, resend.Action.PositionTicks);
            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId == "tab-1");
        }
    }

    [Fact]
    public async Task LaunchTogether_EarlyStartWithoutProgressBeforeTimeout_DemotesFrozenTabAndResendsStartOnFirstProgress()
    {
        var (manager, liveRaw, dispatched, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        var t0 = new DateTimeOffset(2026, 12, 28, 19, 0, 0, TimeSpan.Zero);
        var startTicks = TimeSpan.FromHours(1).Ticks;

        foreach (var (sid, name) in new[] { ("sess-tv", "Living Room TV"), ("sess-tab", "Chrome Tab") })
        {
            liveRaw.Add(new RawSessionDescriptor(
                SessionId: sid,
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin Web",
                DeviceName: name,
                DeviceId: sid + "-dev",
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: true,
                CapabilitiesSupportMediaControl: true,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: t0,
                LastPlaybackCheckInUtc: t0));
        }

        await manager.LaunchTogetherAtAsync(GremlinsId, new[] { "sess-tv", "sess-tab" }, startTicks, t0, CancellationToken.None);

        // TV pauses ready at 1:00:00; Chrome tab emits an early PlaybackStart at 0:00 while unfocused, then freezes (0 progress reports)
        var t1 = t0.AddSeconds(1);
        liveRaw[0] = liveRaw[0] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = startTicks, IsPaused = true, LastPlaybackCheckInUtc = t1 };
        liveRaw[1] = liveRaw[1] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = 0L, IsPaused = false, LastPlaybackCheckInUtc = t1 };

        await manager.HandlePlaybackEventAsync(MakeReport("sess-tv", "Living Room TV", startTicks, isPaused: true, t1), true, t1, CancellationToken.None);
        await manager.HandlePlaybackEventAsync(MakeReport("sess-tab", "Chrome Tab", 0L, isPaused: false, t1), isStartEvent: true, t1, CancellationToken.None);

        // Barrier times out at t0+7s -> frozen tab is demoted back to watch-only while TV starts playing
        var tRelease = t0.AddSeconds(7);
        await manager.RunWatchdogTickAsync(tRelease, CancellationToken.None);

        // 25s later (TV is at 1:00:25), user focuses Chrome tab which emits its first PlaybackProgress at 0:00 -> must NOT rewind TV to 0:00!
        var tFocus = tRelease.AddSeconds(25);
        var expectedTicks = startTicks + TimeSpan.FromSeconds(25).Ticks;
        liveRaw[0] = liveRaw[0] with { PositionTicks = expectedTicks, IsPaused = false, LastPlaybackCheckInUtc = tFocus };
        liveRaw[1] = liveRaw[1] with { PositionTicks = 0L, IsPaused = false, LastPlaybackCheckInUtc = tFocus };

        lock (dispatched)
        {
            dispatched.Clear();
        }

        await manager.HandlePlaybackEventAsync(MakeReport("sess-tab", "Chrome Tab", 0L, isPaused: false, tFocus), isStartEvent: false, tFocus, CancellationToken.None);

        lock (dispatched)
        {
            var resend = Assert.Single(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Equal("sess-tab", resend.Action.TargetSessionId);
            Assert.Equal(expectedTicks, resend.Action.PositionTicks);
            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId == "sess-tv");
        }
    }

    [Fact]
    public async Task JoinExistingGroup_IdleUnfocusedTab_ResendsStartAndHoldsPauseWhenRoomWasPausedBeforeFocus()
    {
        var (manager, liveRaw, dispatched, config) = CreateHarness();
        config.BarrierTimeoutSeconds = 6;
        var t0 = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);
        var pos = TimeSpan.FromMinutes(64).Ticks;

        // 2 TVs playing in an active room, plus 1 idle unfocused Chrome tab
        var three = BuildThreeGremlinsRawSessions(t0, pos);
        liveRaw.Add(three[1]); // LG TV 2
        liveRaw.Add(three[2]); // LG TV 1 HTTP
        liveRaw.Add(three[3]); // LG TV 1 WS
        liveRaw.Add(three[0] with { NowPlayingItemId = null, NowPlayingItemName = null, PositionTicks = null }); // Idle Chrome tab

        await manager.HandlePlaybackEventAsync(
            MakeReport("19370cae6d6900fccd5d1bc21a2cbfd2", "LG Smart TV", pos, isPaused: false, t0),
            isStartEvent: false,
            t0,
            CancellationToken.None);

        string groupId;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(manager.GetStatusDto(t0))))
        {
            groupId = doc.RootElement.GetProperty("activeGroups")[0].GetProperty("groupId").GetString()!;
        }

        // Complete initial 2-TV barrier
        var t1 = t0.AddSeconds(1);
        await manager.HandlePlaybackEventAsync(MakeReport("19370cae6d6900fccd5d1bc21a2cbfd2", "LG Smart TV", pos, isPaused: true, t1), false, t1, CancellationToken.None);
        await manager.HandlePlaybackEventAsync(MakeReport("2f47a525982d64f7f179b514dbb85f89", "LG Smart TV", pos, isPaused: true, t1, supportsMediaControl: false), false, t1, CancellationToken.None);

        // Operator clicks "Join Active Room" on idle unfocused Chrome tab at t0+5s
        var tJoin = t0.AddSeconds(5);
        await manager.JoinExistingGroupAtAsync(groupId, "f2e3a3630b8217e50e13a2fd74d310b1", tJoin, CancellationToken.None);

        // Chrome tab is unfocused -> barrier times out at tJoin+7s -> TVs resume playing
        var tRelease = tJoin.AddSeconds(7);
        await manager.RunWatchdogTickAsync(tRelease, CancellationToken.None);

        // 20s later, operator pauses the room at exactly 1:05:00
        var tPause = tRelease.AddSeconds(20);
        var pausedTarget = TimeSpan.FromMinutes(65).Ticks;
        await manager.ControlGroupAtAsync(groupId, GroupControlCommand.Pause, pausedTarget, null, tPause, CancellationToken.None);

        lock (dispatched)
        {
            dispatched.Clear();
        }

        // 30s after pause, user focuses Chrome tab (which wakes up playing at stale tJoin position!)
        var tFocus = tPause.AddSeconds(30);
        liveRaw[3] = liveRaw[3] with { NowPlayingItemId = GremlinsId, NowPlayingItemName = "Gremlins", PositionTicks = pos, IsPaused = false, LastPlaybackCheckInUtc = tFocus };
        await manager.HandlePlaybackEventAsync(
            MakeReport("f2e3a3630b8217e50e13a2fd74d310b1", "Chrome", pos, isPaused: false, tFocus),
            isStartEvent: false,
            tFocus,
            CancellationToken.None);

        lock (dispatched)
        {
            // Must re-send PlayMedia at 1:05:00 AND Pause just for Chrome tab!
            var playCmd = Assert.Single(dispatched, c => c.Action.Kind == SyncActionKind.PlayMedia);
            Assert.Equal("f2e3a3630b8217e50e13a2fd74d310b1", playCmd.Action.TargetSessionId);
            Assert.Equal(pausedTarget, playCmd.Action.PositionTicks);

            Assert.Contains(dispatched, c =>
                c.Action.Kind == SyncActionKind.Pause
                && c.Action.TargetSessionId == "f2e3a3630b8217e50e13a2fd74d310b1");

            Assert.DoesNotContain(dispatched, c => c.Action.TargetSessionId != "f2e3a3630b8217e50e13a2fd74d310b1");
        }
    }
}
