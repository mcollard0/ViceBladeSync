using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.ViceBladeSync.Sync;

/// <summary>
/// Pure, testable descriptor extracted from Jellyfin's <see cref="SessionInfo"/> so split HTTP/WebSocket
/// session resolution can run deterministically in production and in unit tests.
/// </summary>
public sealed record RawSessionDescriptor(
    string SessionId,
    Guid UserId,
    string UserName,
    string ClientName,
    string DeviceName,
    string DeviceId,
    string RemoteEndPoint,
    bool IsActive,
    bool SessionSupportsMediaControl,
    bool HasActiveController,
    bool HasExplicitCapabilities,
    bool CapabilitiesSupportMediaControl,
    Guid? NowPlayingItemId,
    string? NowPlayingItemName,
    long? PositionTicks,
    bool IsPaused,
    DateTimeOffset LastActivityUtc,
    DateTimeOffset LastPlaybackCheckInUtc);

/// <summary>
/// Represents a bridged split session where HTTP playback reporting lands on <see cref="PlaybackSessionId"/>
/// while the live WebSocket transport lives on <see cref="CommandSessionId"/>.
/// </summary>
public sealed record BridgedSessionPair(
    string PlaybackSessionId,
    string CommandSessionId,
    string UserName,
    string DeviceName,
    string PlaybackClientName,
    string TransportClientName);

/// <summary>
/// Resolved snapshot view of live Jellyfin sessions after bridging split HTTP/WebSocket sessions.
/// </summary>
public sealed record ResolvedSessionSet(
    IReadOnlyList<SessionSnapshot> LiveSessions,
    IReadOnlyDictionary<string, string> CommandSessionIdBySessionId,
    IReadOnlyList<BridgedSessionPair> BridgedPairs);

/// <summary>
/// Resolves Jellyfin 12.4 client sessions, including split HTTP/WebSocket sessions such as
/// <c>Jellyfin for WebOS</c> / <c>Jellyfin Web</c> where the WebSocket (<c>/socket?ApiKey=...</c>)
/// binds to the stored <c>Devices</c> row's client/deviceId while HTTP playback requests bind to
/// a different <c>Authorization</c> header client/deviceId using the same token.
/// </summary>
public static class SessionResolver
{
    private static readonly TimeSpan IdleHttpSessionMaxAge = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PlayingUnpausedMaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PlayingPausedMaxAge = TimeSpan.FromHours(2);

    /// <summary>
    /// Converts a live Jellyfin <see cref="SessionInfo"/> into a <see cref="RawSessionDescriptor"/>.
    /// </summary>
    public static RawSessionDescriptor? FromSessionInfo(SessionInfo? session)
    {
        if (session is null || string.IsNullOrEmpty(session.Id))
        {
            return null;
        }

        var lastActivity = session.LastActivityDate > DateTime.MinValue
            ? new DateTimeOffset(DateTime.SpecifyKind(session.LastActivityDate, DateTimeKind.Utc))
            : DateTimeOffset.MinValue;

        var lastCheckIn = session.LastPlaybackCheckIn > DateTime.MinValue
            ? new DateTimeOffset(DateTime.SpecifyKind(session.LastPlaybackCheckIn, DateTimeKind.Utc))
            : lastActivity;

        var hasActiveController = false;
        if (session.SessionControllers is not null)
        {
            foreach (var controller in session.SessionControllers)
            {
                if (controller is not null && controller.IsSessionActive && controller.SupportsMediaControl)
                {
                    hasActiveController = true;
                    break;
                }
            }
        }

        var caps = session.Capabilities;
        var capsSupportControl = caps?.SupportsMediaControl ?? false;
        var hasExplicitCaps = caps is not null
            && (caps.SupportsMediaControl
                || (caps.PlayableMediaTypes is not null && caps.PlayableMediaTypes.Count > 0)
                || (caps.SupportedCommands is not null && caps.SupportedCommands.Count > 0));

        var itemId = session.NowPlayingItem?.Id ?? session.FullNowPlayingItem?.Id;
        var itemName = session.NowPlayingItem?.Name ?? session.FullNowPlayingItem?.Name;

        return new RawSessionDescriptor(
            SessionId: session.Id,
            UserId: session.UserId,
            UserName: session.UserName ?? "Viewer",
            ClientName: session.Client ?? "Jellyfin Client",
            DeviceName: session.DeviceName ?? "Device",
            DeviceId: session.DeviceId ?? string.Empty,
            RemoteEndPoint: session.RemoteEndPoint ?? string.Empty,
            IsActive: session.IsActive,
            SessionSupportsMediaControl: session.SupportsMediaControl,
            HasActiveController: hasActiveController,
            HasExplicitCapabilities: hasExplicitCaps,
            CapabilitiesSupportMediaControl: capsSupportControl,
            NowPlayingItemId: itemId,
            NowPlayingItemName: itemName,
            PositionTicks: session.PlayState?.PositionTicks,
            IsPaused: session.PlayState?.IsPaused ?? false,
            LastActivityUtc: lastActivity,
            LastPlaybackCheckInUtc: lastCheckIn);
    }

    /// <summary>
    /// Resolves raw Jellyfin sessions into unified <see cref="SessionSnapshot"/> records,
    /// pairing split HTTP playback/capability sessions with their sibling live WebSocket sessions.
    /// </summary>
    public static ResolvedSessionSet Resolve(IReadOnlyList<RawSessionDescriptor> rawSessions, DateTimeOffset nowUtc)
    {
        var commandBySession = new Dictionary<string, string>(StringComparer.Ordinal);
        var bridgedPairs = new List<BridgedSessionPair>();

        if (rawSessions.Count == 0)
        {
            return new ResolvedSessionSet(Array.Empty<SessionSnapshot>(), commandBySession, bridgedPairs);
        }

        // 1. Identify split HTTP candidates (no active WS controller, recently active, playing or capability-advertised)
        //    and candidate WS transport donors (active WS controller, not currently playing media themselves).
        var splitHttpCandidates = new List<RawSessionDescriptor>();
        var wsDonorCandidates = new List<RawSessionDescriptor>();

        foreach (var s in rawSessions)
        {
            if (s.UserId == Guid.Empty)
            {
                continue;
            }

            var isPlaying = s.NowPlayingItemId.HasValue;
            if (!s.HasActiveController)
            {
                if (IsRecentlyActiveHttpCandidate(s, nowUtc))
                {
                    splitHttpCandidates.Add(s);
                }
            }
            else if (!isPlaying)
            {
                wsDonorCandidates.Add(s);
            }
        }

        // 2. Score all safe (HTTP playback/capability session B -> WS donor A) pairs and assign greedily 1-to-1.
        var scoredPairs = new List<(int Score, RawSessionDescriptor Playback, RawSessionDescriptor Donor)>();
        foreach (var playback in splitHttpCandidates)
        {
            foreach (var donor in wsDonorCandidates)
            {
                var score = ScoreSplitPair(playback, donor);
                if (score > 0)
                {
                    scoredPairs.Add((score, playback, donor));
                }
            }
        }

        scoredPairs.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0)
            {
                return cmp;
            }

            return string.CompareOrdinal(a.Playback.SessionId, b.Playback.SessionId);
        });

        var matchedDonorByPlaybackId = new Dictionary<string, RawSessionDescriptor>(StringComparer.Ordinal);
        var consumedDonorIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (_, playback, donor) in scoredPairs)
        {
            if (matchedDonorByPlaybackId.ContainsKey(playback.SessionId) || consumedDonorIds.Contains(donor.SessionId))
            {
                continue;
            }

            matchedDonorByPlaybackId[playback.SessionId] = donor;
            consumedDonorIds.Add(donor.SessionId);
            commandBySession[playback.SessionId] = donor.SessionId;
            bridgedPairs.Add(new BridgedSessionPair(
                PlaybackSessionId: playback.SessionId,
                CommandSessionId: donor.SessionId,
                UserName: playback.UserName,
                DeviceName: playback.DeviceName,
                PlaybackClientName: playback.ClientName,
                TransportClientName: donor.ClientName));
        }

        // 3. Emit unified snapshots for all relevant active sessions.
        var liveSessions = new List<SessionSnapshot>(rawSessions.Count);
        foreach (var s in rawSessions)
        {
            if (consumedDonorIds.Contains(s.SessionId))
            {
                // Absorbed as the WebSocket transport for its paired HTTP playback session.
                continue;
            }

            if (matchedDonorByPlaybackId.TryGetValue(s.SessionId, out var donor))
            {
                liveSessions.Add(new SessionSnapshot(
                    SessionId: s.SessionId,
                    UserId: s.UserId,
                    UserName: s.UserName,
                    ClientName: s.ClientName,
                    DeviceName: s.DeviceName,
                    DeviceId: s.DeviceId,
                    SupportsMediaControl: true,
                    NowPlayingItemId: s.NowPlayingItemId,
                    NowPlayingItemName: s.NowPlayingItemName,
                    PositionTicks: s.PositionTicks,
                    IsPaused: s.IsPaused,
                    LastPlaybackCheckInUtc: s.LastPlaybackCheckInUtc,
                    CommandSessionId: donor.SessionId,
                    IsBridgedSession: true,
                    TransportClientName: donor.ClientName,
                    UncontrollableReason: null));
                continue;
            }

            var isPlaying = s.NowPlayingItemId.HasValue;
            var directlyControllable = s.HasActiveController
                && (s.SessionSupportsMediaControl || !s.HasExplicitCapabilities);

            if (directlyControllable)
            {
                commandBySession[s.SessionId] = s.SessionId;
                liveSessions.Add(new SessionSnapshot(
                    SessionId: s.SessionId,
                    UserId: s.UserId,
                    UserName: s.UserName,
                    ClientName: s.ClientName,
                    DeviceName: s.DeviceName,
                    DeviceId: s.DeviceId,
                    SupportsMediaControl: true,
                    NowPlayingItemId: s.NowPlayingItemId,
                    NowPlayingItemName: s.NowPlayingItemName,
                    PositionTicks: s.PositionTicks,
                    IsPaused: s.IsPaused,
                    LastPlaybackCheckInUtc: s.LastPlaybackCheckInUtc,
                    CommandSessionId: s.SessionId,
                    IsBridgedSession: false,
                    TransportClientName: null,
                    UncontrollableReason: null));
                continue;
            }

            // Keep recently-active playing sessions (even if not controllable) so QuickSync can display them
            // with a clear diagnostic reason instead of silently hiding them.
            if (isPlaying && IsRecentlyActivePlaying(s, nowUtc))
            {
                var reason = !s.HasActiveController
                    ? "No active WebSocket remote-control connection"
                    : "Client reported remote media control disabled";

                liveSessions.Add(new SessionSnapshot(
                    SessionId: s.SessionId,
                    UserId: s.UserId,
                    UserName: s.UserName,
                    ClientName: s.ClientName,
                    DeviceName: s.DeviceName,
                    DeviceId: s.DeviceId,
                    SupportsMediaControl: false,
                    NowPlayingItemId: s.NowPlayingItemId,
                    NowPlayingItemName: s.NowPlayingItemName,
                    PositionTicks: s.PositionTicks,
                    IsPaused: s.IsPaused,
                    LastPlaybackCheckInUtc: s.LastPlaybackCheckInUtc,
                    CommandSessionId: null,
                    IsBridgedSession: false,
                    TransportClientName: null,
                    UncontrollableReason: reason));
            }
        }

        return new ResolvedSessionSet(liveSessions, commandBySession, bridgedPairs);
    }

    /// <summary>
    /// Decodes a Jellyfin Web / WebOS base64-encoded <c>UserAgent|TimestampMs</c> DeviceId
    /// (handling Jellyfin's <c>1</c>-substituted base64 padding).
    /// </summary>
    public static bool TryParseWebDeviceId(string? deviceId, out string uaPrefix, out long? timestampMs)
    {
        uaPrefix = string.Empty;
        timestampMs = null;

        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length < 16)
        {
            return false;
        }

        // Jellyfin Web encodes deviceId with btoa(...) and substitutes trailing '=' padding with '1'.
        // Note: a single '=' substituted with '1' decodes as ASCII '5' if not reversed, inflating a 13-digit
        // Unix ms timestamp to 14 digits. Evaluate candidates and prefer an exact 13-digit ms timestamp.
        string? bestPrefix = null;
        long? bestTs = null;
        var bestScore = -1;

        var maxReplace = 0;
        for (var i = deviceId.Length - 1; i >= 0 && maxReplace < 2 && deviceId[i] == '1'; i--)
        {
            maxReplace++;
        }

        for (var replaceCount = 0; replaceCount <= maxReplace; replaceCount++)
        {
            var candidate = replaceCount == 0
                ? deviceId
                : string.Concat(deviceId.AsSpan(0, deviceId.Length - replaceCount), new string('=', replaceCount));

            if (!TryDecodePrintableBase64(candidate, out var decoded))
            {
                continue;
            }

            var pipeIdx = decoded.LastIndexOf('|');
            if (pipeIdx <= 4)
            {
                continue;
            }

            var prefix = decoded[..pipeIdx].Trim();
            var suffix = decoded[(pipeIdx + 1)..].Trim();
            if (prefix.Length < 5)
            {
                continue;
            }

            long? parsedTs = long.TryParse(suffix, out var ts) ? ts : null;
            var candidateScore = 1;
            if (parsedTs.HasValue)
            {
                // Standard JavaScript Date.now() Unix millisecond timestamps are 13 digits (2001..2286).
                candidateScore = suffix.Length == 13 ? 3 : 2;
            }

            if (candidateScore > bestScore)
            {
                bestScore = candidateScore;
                bestPrefix = prefix;
                bestTs = parsedTs;
            }
        }

        if (bestPrefix is null)
        {
            return false;
        }

        uaPrefix = bestPrefix;
        timestampMs = bestTs;
        return true;
    }

    internal static string NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return string.Empty;
        }

        var trimmed = endpoint.Trim();
        if (trimmed.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }

        return trimmed;
    }

    private static bool IsRecentlyActiveHttpCandidate(RawSessionDescriptor s, DateTimeOffset nowUtc)
    {
        if (s.NowPlayingItemId.HasValue)
        {
            return IsRecentlyActivePlaying(s, nowUtc);
        }

        if (!s.CapabilitiesSupportMediaControl || !s.IsActive)
        {
            return false;
        }

        return s.LastActivityUtc > DateTimeOffset.MinValue
            && (nowUtc - s.LastActivityUtc) <= IdleHttpSessionMaxAge;
    }

    private static bool IsRecentlyActivePlaying(RawSessionDescriptor s, DateTimeOffset nowUtc)
    {
        var refTime = s.LastPlaybackCheckInUtc > s.LastActivityUtc
            ? s.LastPlaybackCheckInUtc
            : s.LastActivityUtc;
        if (refTime <= DateTimeOffset.MinValue)
        {
            return false;
        }

        var age = nowUtc - refTime;
        return s.IsPaused
            ? age <= PlayingPausedMaxAge
            : age <= PlayingUnpausedMaxAge;
    }

    private static int ScoreSplitPair(RawSessionDescriptor playback, RawSessionDescriptor donor)
    {
        if (string.Equals(playback.SessionId, donor.SessionId, StringComparison.Ordinal))
        {
            return 0;
        }

        if (playback.UserId != donor.UserId || playback.UserId == Guid.Empty)
        {
            return 0;
        }

        // If both sessions have remote IP addresses, they must originate from the same endpoint.
        var epA = NormalizeEndpoint(playback.RemoteEndPoint);
        var epB = NormalizeEndpoint(donor.RemoteEndPoint);
        if (!string.IsNullOrEmpty(epA) && !string.IsNullOrEmpty(epB)
            && !string.Equals(epA, epB, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var exactDeviceId = !string.IsNullOrEmpty(playback.DeviceId)
            && string.Equals(playback.DeviceId, donor.DeviceId, StringComparison.OrdinalIgnoreCase);

        var sameDeviceName = !string.IsNullOrWhiteSpace(playback.DeviceName)
            && string.Equals(playback.DeviceName, donor.DeviceName, StringComparison.OrdinalIgnoreCase);

        var sameUaPrefix = false;
        long? webIdDeltaMs = null;
        if (TryParseWebDeviceId(playback.DeviceId, out var uaA, out var tsA)
            && TryParseWebDeviceId(donor.DeviceId, out var uaB, out var tsB))
        {
            sameUaPrefix = string.Equals(uaA, uaB, StringComparison.OrdinalIgnoreCase);
            if (tsA.HasValue && tsB.HasValue)
            {
                webIdDeltaMs = Math.Abs(tsA.Value - tsB.Value);
            }
        }

        // Must share at least one concrete device identity signal.
        if (!exactDeviceId && !sameUaPrefix && !sameDeviceName)
        {
            return 0;
        }

        // Anti-hijack guard: never steal an unrelated idle unified device's WebSocket!
        // A legitimate split-session donor either never received Capabilities/Full (!HasExplicitCapabilities),
        // shares the exact same DeviceId, has a wrapper/web ClientName mismatch (e.g. "Jellyfin for WebOS" vs "Jellyfin Web"),
        // or shares the same decoded browser UA with closely created DeviceId timestamps.
        var clientMismatch = !string.Equals(playback.ClientName, donor.ClientName, StringComparison.OrdinalIgnoreCase);
        var closeWebTimestamps = sameUaPrefix && webIdDeltaMs.HasValue && webIdDeltaMs.Value <= TimeSpan.FromMinutes(10).TotalMilliseconds;

        if (donor.HasExplicitCapabilities && !exactDeviceId && !clientMismatch && !closeWebTimestamps)
        {
            return 0;
        }

        var score = 0;

        if (exactDeviceId)
        {
            score += 1000;
        }

        if (sameUaPrefix)
        {
            score += 500;
            if (webIdDeltaMs.HasValue)
            {
                if (webIdDeltaMs.Value <= TimeSpan.FromMinutes(10).TotalMilliseconds)
                {
                    score += 250;
                }
                else if (webIdDeltaMs.Value <= TimeSpan.FromHours(24).TotalMilliseconds)
                {
                    score += 100;
                }
            }
        }

        if (sameDeviceName)
        {
            score += 250;
        }

        if (!donor.HasExplicitCapabilities)
        {
            score += 300;
        }

        if (clientMismatch)
        {
            score += 150;
        }

        if (playback.NowPlayingItemId.HasValue)
        {
            score += 200;
        }

        if (playback.CapabilitiesSupportMediaControl)
        {
            score += 100;
        }

        if (playback.LastActivityUtc > DateTimeOffset.MinValue && donor.LastActivityUtc > DateTimeOffset.MinValue)
        {
            var activityGap = Math.Abs((playback.LastActivityUtc - donor.LastActivityUtc).TotalSeconds);
            if (activityGap <= 60)
            {
                score += 100;
            }
            else if (activityGap <= 600)
            {
                score += 50;
            }
            else if (activityGap <= 3600)
            {
                score += 20;
            }
        }

        return score;
    }

    private static bool TryDecodePrintableBase64(string candidate, out string decoded)
    {
        decoded = string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(candidate);
            var str = Encoding.UTF8.GetString(bytes);
            if (IsPrintableAsciiText(str))
            {
                decoded = str;
                return true;
            }
        }
        catch (FormatException)
        {
        }

        return false;
    }

    private static bool IsPrintableAsciiText(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return false;
        }

        foreach (var ch in s)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }
}
