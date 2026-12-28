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
}
