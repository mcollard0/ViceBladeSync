using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using Xunit;

namespace Jellyfin.Plugin.ViceBladeSync.Tests;

public class SessionResolverTests
{
    private static readonly Guid UserMcollard = Guid.Parse("ff443b55-847f-47bb-8e7e-b7207399bc83");
    private static readonly Guid GremlinsItemId = Guid.Parse("9e062b65-70b8-72ec-bf45-b76272654540");

    // Exact Jellyfin Web / WebOS base64-encoded DeviceIds (with '=' replaced by '1')
    private const string ChromeDeviceId =
        "TW96aWxsYS81LjAgKFgxMTsgTGludXggeDg2XzY0KSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvMTUzLjAuMC4wIFNhZmFyaS81MzcuMzZ8MTc5MTY1OTM2MDkyNQ11";

    private const string LgTv2UnifiedDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5NzcyMjU5MjcyNg11";

    private const string LgTv1WebOsSocketDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5Nzc4NzE5MzY3MA11";

    private const string LgTv1HttpPlaybackDeviceId =
        "TW96aWxsYS81LjAgKFdlYjBTOyBMaW51eC9TbWFydFRWKSBBcHBsZVdlYktpdC81MzcuMzYgKEtIVE1MLCBsaWtlIEdlY2tvKSBDaHJvbWUvNjguMC4zNDQwLjEwNiBTYWZhcmkvNTM3LjM2IFdlYkFwcE1hbmFnZXJ8MTc5Nzc4NzI5MTkwOQ11";

    private static string EncodeJellyfinWebId(string ua, long tsMs)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ua}|{tsMs}")).Replace('=', '1');
    }

    [Fact]
    public void ThreeDevicesPlayingGremlins_BridgesSplitWebOsSession_ReturnsAllThreeControllable()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 10, 0, TimeSpan.Zero);

        var raw = new List<RawSessionDescriptor>
        {
            // 1. Chrome Desktop (unified)
            new(
                SessionId: "sess-chrome",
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
                NowPlayingItemId: GremlinsItemId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: TimeSpan.FromMinutes(127).Ticks,
                IsPaused: false,
                LastActivityUtc: now.AddSeconds(-2),
                LastPlaybackCheckInUtc: now.AddSeconds(-2)),

            // 2. LG Smart TV #2 (unified)
            new(
                SessionId: "sess-lgtv2",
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
                NowPlayingItemId: GremlinsItemId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: TimeSpan.FromMinutes(127).Ticks,
                IsPaused: false,
                LastActivityUtc: now.AddSeconds(-4),
                LastPlaybackCheckInUtc: now.AddSeconds(-4)),

            // 3a. LG Smart TV #1 (HTTP playback session — no WebSocket controller!)
            new(
                SessionId: "sess-lgtv1-http",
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
                NowPlayingItemId: GremlinsItemId,
                NowPlayingItemName: "Gremlins",
                PositionTicks: TimeSpan.FromMinutes(127).Add(TimeSpan.FromSeconds(28)).Ticks,
                IsPaused: false,
                LastActivityUtc: now.AddSeconds(-3),
                LastPlaybackCheckInUtc: now.AddSeconds(-3)),

            // 3b. LG Smart TV #1 (Orphaned WebOS WebSocket session — has live controller, no playback!)
            new(
                SessionId: "sess-lgtv1-ws",
                UserId: UserMcollard,
                UserName: "Mcollard",
                ClientName: "Jellyfin for WebOS",
                DeviceName: "LG Smart TV",
                DeviceId: LgTv1WebOsSocketDeviceId,
                RemoteEndPoint: "75.175.70.242",
                IsActive: true,
                SessionSupportsMediaControl: true,
                HasActiveController: true,
                HasExplicitCapabilities: false,
                CapabilitiesSupportMediaControl: false,
                NowPlayingItemId: null,
                NowPlayingItemName: null,
                PositionTicks: null,
                IsPaused: false,
                LastActivityUtc: now.AddMinutes(-45),
                LastPlaybackCheckInUtc: DateTimeOffset.MinValue),
        };

        var result = SessionResolver.Resolve(raw, now);

        // Exactly 3 controllable sessions — no duplicate ghost WebOS session!
        var controllable = result.LiveSessions.Where(s => s.SupportsMediaControl).ToList();
        Assert.Equal(3, controllable.Count);
        Assert.Equal(3, result.LiveSessions.Count);
        Assert.DoesNotContain(result.LiveSessions, s => s.SessionId == "sess-lgtv1-ws");

        var bridged = Assert.Single(controllable, s => s.SessionId == "sess-lgtv1-http");
        Assert.True(bridged.IsBridgedSession);
        Assert.Equal("sess-lgtv1-ws", bridged.EffectiveCommandSessionId);
        Assert.Equal("Jellyfin for WebOS", bridged.TransportClientName);
        Assert.Equal(GremlinsItemId, bridged.NowPlayingItemId);

        Assert.Equal("sess-chrome", result.CommandSessionIdBySessionId["sess-chrome"]);
        Assert.Equal("sess-lgtv2", result.CommandSessionIdBySessionId["sess-lgtv2"]);
        Assert.Equal("sess-lgtv1-ws", result.CommandSessionIdBySessionId["sess-lgtv1-http"]);

        var pair = Assert.Single(result.BridgedPairs);
        Assert.Equal("sess-lgtv1-http", pair.PlaybackSessionId);
        Assert.Equal("sess-lgtv1-ws", pair.CommandSessionId);
    }

    [Fact]
    public void PostServerRestart_WithoutCapabilitiesRepost_StillResolvesAndBridgesAllThreeDevices()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 15, 0, TimeSpan.Zero);

        var raw = new List<RawSessionDescriptor>
        {
            // Chrome reconnected WS + sent Progress without re-posting Capabilities/Full
            new("sess-chrome", UserMcollard, "Mcollard", "Jellyfin Web", "Chrome", ChromeDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: true, HasActiveController: true,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                GremlinsItemId, "Gremlins", TimeSpan.FromMinutes(130).Ticks, false, now.AddSeconds(-2), now.AddSeconds(-2)),

            // LG TV #2 reconnected WS + sent Progress without re-posting Capabilities/Full
            new("sess-lgtv2", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv2UnifiedDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: true, HasActiveController: true,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                GremlinsItemId, "Gremlins", TimeSpan.FromMinutes(130).Ticks, false, now.AddSeconds(-3), now.AddSeconds(-3)),

            // LG TV #1 HTTP playing without re-posting Capabilities/Full
            new("sess-lgtv1-http", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv1HttpPlaybackDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: false,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                GremlinsItemId, "Gremlins", TimeSpan.FromMinutes(130).Ticks, false, now.AddSeconds(-4), now.AddSeconds(-4)),

            // LG TV #1 WebOS WS reconnected
            new("sess-lgtv1-ws", UserMcollard, "Mcollard", "Jellyfin for WebOS", "LG Smart TV", LgTv1WebOsSocketDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: true,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                null, null, null, false, now.AddSeconds(-10), DateTimeOffset.MinValue),
        };

        var result = SessionResolver.Resolve(raw, now);

        Assert.Equal(3, result.LiveSessions.Count(s => s.SupportsMediaControl));
        Assert.Equal("sess-lgtv1-ws", result.CommandSessionIdBySessionId["sess-lgtv1-http"]);
    }

    [Fact]
    public void AntiHijack_DoesNotStealUnrelatedIdleUnifiedTvWebSocket()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 20, 0, TimeSpan.Zero);

        var raw = new List<RawSessionDescriptor>
        {
            // LG Smart TV #2 is genuinely IDLE on its own unified Jellyfin Web session (with explicit capabilities!)
            new("sess-lgtv2-idle", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv2UnifiedDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: true, HasActiveController: true,
                HasExplicitCapabilities: true, CapabilitiesSupportMediaControl: true,
                null, null, null, false, now.AddMinutes(-2), DateTimeOffset.MinValue),

            // LG Smart TV #1 is playing Gremlins, but its WebSocket is genuinely disconnected (no orphan WS exists)
            new("sess-lgtv1-nowebsocket", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv1HttpPlaybackDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: false,
                HasExplicitCapabilities: true, CapabilitiesSupportMediaControl: true,
                GremlinsItemId, "Gremlins", TimeSpan.FromMinutes(40).Ticks, false, now.AddSeconds(-5), now.AddSeconds(-5)),
        };

        var result = SessionResolver.Resolve(raw, now);

        Assert.Empty(result.BridgedPairs);

        var tv2 = Assert.Single(result.LiveSessions, s => s.SessionId == "sess-lgtv2-idle");
        Assert.True(tv2.SupportsMediaControl);
        Assert.Equal("sess-lgtv2-idle", tv2.EffectiveCommandSessionId);

        var tv1 = Assert.Single(result.LiveSessions, s => s.SessionId == "sess-lgtv1-nowebsocket");
        Assert.False(tv1.SupportsMediaControl);
        Assert.False(string.IsNullOrWhiteSpace(tv1.UncontrollableReason));
    }

    [Fact]
    public void DifferentRemoteEndpoints_NeverBridgeAcrossNetworks()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 20, 0, TimeSpan.Zero);

        var raw = new List<RawSessionDescriptor>
        {
            new("sess-home-http", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv1HttpPlaybackDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: false,
                HasExplicitCapabilities: true, CapabilitiesSupportMediaControl: true,
                GremlinsItemId, "Gremlins", TimeSpan.FromMinutes(10).Ticks, false, now.AddSeconds(-3), now.AddSeconds(-3)),

            new("sess-remote-ws", UserMcollard, "Mcollard", "Jellyfin for WebOS", "LG Smart TV", LgTv1WebOsSocketDeviceId, "198.51.100.42",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: true,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                null, null, null, false, now.AddSeconds(-3), DateTimeOffset.MinValue),
        };

        var result = SessionResolver.Resolve(raw, now);

        Assert.Empty(result.BridgedPairs);
        var http = Assert.Single(result.LiveSessions, s => s.SessionId == "sess-home-http");
        Assert.False(http.SupportsMediaControl);
    }

    [Fact]
    public void TwoSplitLgSmartTvsOnSameLan_AssignCorrect1To1PairsByDeviceTimestamp()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 20, 0, TimeSpan.Zero);
        const string webOsUa = "Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36 Chrome/68.0.3440.106 WebAppManager";

        var raw = new List<RawSessionDescriptor>
        {
            // TV A created at T=1797000000000 (WS) and T+60s (HTTP)
            new("tvA-http", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", EncodeJellyfinWebId(webOsUa, 1797000060000), "::ffff:75.175.70.242",
                true, false, false, true, true, GremlinsItemId, "Gremlins", 1000, false, now.AddSeconds(-2), now.AddSeconds(-2)),
            new("tvA-ws", UserMcollard, "Mcollard", "Jellyfin for WebOS", "LG Smart TV", EncodeJellyfinWebId(webOsUa, 1797000000000), "75.175.70.242",
                true, false, true, false, false, null, null, null, false, now.AddMinutes(-20), DateTimeOffset.MinValue),

            // TV B created 5 days later at T=1797432000000 (WS) and T+45s (HTTP)
            new("tvB-http", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", EncodeJellyfinWebId(webOsUa, 1797432045000), "75.175.70.242",
                true, false, false, true, true, GremlinsItemId, "Gremlins", 2000, false, now.AddSeconds(-3), now.AddSeconds(-3)),
            new("tvB-ws", UserMcollard, "Mcollard", "Jellyfin for WebOS", "LG Smart TV", EncodeJellyfinWebId(webOsUa, 1797432000000), "75.175.70.242",
                true, false, true, false, false, null, null, null, false, now.AddMinutes(-10), DateTimeOffset.MinValue),
        };

        var result = SessionResolver.Resolve(raw, now);

        Assert.Equal(2, result.BridgedPairs.Count);
        Assert.Equal("tvA-ws", result.CommandSessionIdBySessionId["tvA-http"]);
        Assert.Equal("tvB-ws", result.CommandSessionIdBySessionId["tvB-http"]);
    }

    [Fact]
    public void IdleSplitWebOsTv_BridgesForLaunchTogetherBeforePlaybackStarts()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 20, 0, TimeSpan.Zero);

        var raw = new List<RawSessionDescriptor>
        {
            new("tv1-http-idle", UserMcollard, "Mcollard", "Jellyfin Web", "LG Smart TV", LgTv1HttpPlaybackDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: false,
                HasExplicitCapabilities: true, CapabilitiesSupportMediaControl: true,
                null, null, null, false, now.AddSeconds(-15), DateTimeOffset.MinValue),
            new("tv1-ws-idle", UserMcollard, "Mcollard", "Jellyfin for WebOS", "LG Smart TV", LgTv1WebOsSocketDeviceId, "75.175.70.242",
                IsActive: true, SessionSupportsMediaControl: false, HasActiveController: true,
                HasExplicitCapabilities: false, CapabilitiesSupportMediaControl: false,
                null, null, null, false, now.AddSeconds(-15), DateTimeOffset.MinValue),
        };

        var result = SessionResolver.Resolve(raw, now);

        var single = Assert.Single(result.LiveSessions);
        Assert.Equal("tv1-http-idle", single.SessionId);
        Assert.True(single.SupportsMediaControl);
        Assert.True(single.IsBridgedSession);
        Assert.Equal("tv1-ws-idle", single.EffectiveCommandSessionId);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Web0S)", 1797787193670L)] // mod 3 == 0 (no padding)
    [InlineData("Mozilla/5.0 (Web0S!)", 1797787193670L)] // mod 3 == 1 ('==' -> '11')
    [InlineData("Mozilla/5.0 (Web0S!!)", 1797787193670L)] // mod 3 == 2 ('=' -> '1', avoiding ASCII '5' corruption)
    public void TryParseWebDeviceId_HandlesAllBase64PaddingLengthsAccurately(string ua, long expectedTs)
    {
        var encoded = EncodeJellyfinWebId(ua, expectedTs);

        var ok = SessionResolver.TryParseWebDeviceId(encoded, out var parsedUa, out var parsedTs);

        Assert.True(ok);
        Assert.Equal(ua, parsedUa);
        Assert.Equal(expectedTs, parsedTs);
    }
}
