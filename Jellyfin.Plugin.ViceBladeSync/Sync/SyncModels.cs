using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ViceBladeSync.Sync;

/// <summary>
/// Lifecycle phase of an active synchronization group.
/// </summary>
public enum SyncGroupPhase
{
    /// <summary>
    /// Waiting for a joining viewer's 4-second cinema pre-roll bumper to finish before barrier alignment.
    /// </summary>
    PreRollWaiting = 0,

    /// <summary>
    /// Holding participants in a paused barrier until all active sessions buffer and align to the target position.
    /// </summary>
    BarrierAligning = 1,

    /// <summary>
    /// Steady-state synchronized playback with event mirroring and drift protection.
    /// </summary>
    Synced = 2,
}

/// <summary>
/// Room-wide operator transport commands issued from the Quick-Sync portal.
/// </summary>
public enum GroupControlCommand
{
    Pause = 0,
    Resume = 1,
    Seek = 2,
    ReSync = 3,
}

/// <summary>
/// Lightweight, immutable snapshot of a Jellyfin client session at an event or watchdog instant.
/// </summary>
public sealed record SessionSnapshot(
    string SessionId,
    Guid UserId,
    string UserName,
    string ClientName,
    string DeviceName,
    string DeviceId,
    bool SupportsMediaControl,
    Guid? NowPlayingItemId,
    string? NowPlayingItemName,
    long? PositionTicks,
    bool IsPaused,
    DateTimeOffset LastPlaybackCheckInUtc,
    string? CommandSessionId = null,
    bool IsBridgedSession = false,
    string? TransportClientName = null,
    string? UncontrollableReason = null)
{
    /// <summary>
    /// Gets the session ID that owns the live WebSocket controller for outbound commands.
    /// Equals <see cref="SessionId"/> for unified sessions, or the paired WebSocket sibling ID for split sessions.
    /// </summary>
    public string EffectiveCommandSessionId =>
        string.IsNullOrEmpty(CommandSessionId) ? SessionId : CommandSessionId;
}

/// <summary>
/// Tracks short-lived suppression expectations after the plugin dispatches a remote command to a session,
/// preventing stale in-flight progress packets or I-frame keyframe snaps from triggering echo loops.
/// </summary>
public sealed record CommandSuppressionWindow(
    bool? ExpectedIsPaused,
    long? TargetPositionTicks,
    long PositionToleranceTicks,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Watches a session that received an initial <see cref="SyncActionKind.PlayMedia"/> command
/// (such as an unfocused browser tab that defers playback until given focus) for its first
/// play time index notification, re-sending start at the updated group position for just that device.
/// </summary>
public sealed class PendingPlayWatch
{
    public required string SessionId { get; init; }

    public required string GroupId { get; init; }

    public required Guid ItemId { get; init; }

    public required long InitialCommandedTicks { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset ExpiresAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether at least one non-automated <c>PlaybackProgress</c>
    /// time-index notification has arrived from the client prior to catch-up restart.
    /// </summary>
    public bool HasReceivedProgressReport { get; set; }

    /// <summary>
    /// Gets or sets how many targeted catch-up <c>PlayMedia</c> re-sends have been dispatched.
    /// </summary>
    public int RestartCount { get; set; }

    public DateTimeOffset? RestartDispatchedAtUtc { get; set; }

    public long? RestartTargetTicks { get; set; }

    public DateTimeOffset? DisconnectedSinceUtc { get; set; }

    /// <summary>
    /// Returns <see langword="true"/> while waiting for a recently re-sent <c>PlayMedia</c> command
    /// to tear down the stale stream and start the new stream, preventing false dropout detaches.
    /// </summary>
    public bool IsInRestartGraceWindow(DateTimeOffset nowUtc) =>
        RestartCount > 0
        && RestartDispatchedAtUtc.HasValue
        && (nowUtc - RestartDispatchedAtUtc.Value) <= TimeSpan.FromSeconds(10);
}

/// <summary>
/// Mutable per-participant synchronization state inside a <see cref="SyncGroup"/>.
/// </summary>
public sealed class ParticipantState
{
    public required string SessionId { get; init; }

    public required Guid UserId { get; init; }

    public required string UserName { get; init; }

    public required string ClientName { get; set; }

    public required string DeviceName { get; set; }

    public required string DeviceId { get; set; }

    public long LastReportedPositionTicks { get; set; }

    public DateTimeOffset LastReportUtc { get; set; }

    public DateTimeOffset LastSessionCheckInUtc { get; set; }

    public bool IsPaused { get; set; }

    public bool BarrierReady { get; set; }

    public int BarrierSeekAttempts { get; set; }

    public DateTimeOffset? LastBarrierCommandUtc { get; set; }

    public DateTimeOffset? LastCorrectiveSeekUtc { get; set; }

    public DateTimeOffset? LostControlSinceUtc { get; set; }

    public bool IsBridgedSession { get; set; }

    public string? TransportClientName { get; set; }

    public CommandSuppressionWindow? Suppression { get; set; }

    /// <summary>
    /// Gets a short 4-character session identifier tag used to disambiguate identical device models in logs and UI.
    /// </summary>
    public string ShortSessionTag =>
        SessionId.Length >= 4 ? SessionId[..4] : SessionId;

    /// <summary>
    /// Gets a value indicating whether this client is an Android TV client where native OS toasts are brief.
    /// </summary>
    public bool IsAndroidTv =>
        ClientName.Contains("Android TV", StringComparison.OrdinalIgnoreCase)
        || ClientName.Contains("AndroidTv", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Computes the wall-clock interpolated playback position at <paramref name="nowUtc"/>.
    /// </summary>
    public long EstimatePositionTicks(DateTimeOffset nowUtc)
    {
        if (IsPaused)
        {
            return Math.Max(0L, LastReportedPositionTicks);
        }

        var elapsed = nowUtc - LastReportUtc;
        if (elapsed <= TimeSpan.Zero)
        {
            return Math.Max(0L, LastReportedPositionTicks);
        }

        // Cap interpolation at 15s so a silently stalled client doesn't extrapolate infinitely.
        var cappedTicks = Math.Min(elapsed.Ticks, TimeSpan.FromSeconds(15).Ticks);
        return Math.Max(0L, LastReportedPositionTicks + cappedTicks);
    }
}

/// <summary>
/// Represents an active synchronized watch room for a specific media item.
/// </summary>
public sealed class SyncGroup
{
    public string GroupId { get; init; } = Guid.NewGuid().ToString("N");

    public required Guid ItemId { get; init; }

    public required string ItemName { get; set; }

    public required string LeaderSessionId { get; set; }

    public SyncGroupPhase Phase { get; set; } = SyncGroupPhase.BarrierAligning;

    public long AnchorPositionTicks { get; set; }

    public DateTimeOffset AnchorUpdatedUtc { get; set; }

    public bool GroupIsPaused { get; set; } = true;

    public long BarrierTargetTicks { get; set; }

    public DateTimeOffset BarrierStartedUtc { get; set; }

    public DateTimeOffset? PreRollWaitDeadlineUtc { get; set; }

    /// <summary>
    /// Sessions invited via "Launch Together" that are still loading the pre-roll or main item.
    /// </summary>
    public HashSet<string> PendingLaunchSessionIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-session watches for devices sent an initial <see cref="SyncActionKind.PlayMedia"/> command
    /// that may defer playback until focused (e.g. background Jellyfin Web browser tabs).
    /// </summary>
    public Dictionary<string, PendingPlayWatch> PlayWatches { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, ParticipantState> Participants { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Computes the authoritative group playback position at <paramref name="nowUtc"/>.
    /// </summary>
    public long EstimateGroupPositionTicks(DateTimeOffset nowUtc)
    {
        if (GroupIsPaused || Phase != SyncGroupPhase.Synced)
        {
            return Math.Max(0L, AnchorPositionTicks);
        }

        var elapsed = nowUtc - AnchorUpdatedUtc;
        return Math.Max(0L, AnchorPositionTicks + Math.Max(0L, elapsed.Ticks));
    }

    /// <summary>
    /// Updates the authoritative group timeline anchor.
    /// </summary>
    public void SetAnchor(long positionTicks, bool isPaused, DateTimeOffset nowUtc)
    {
        AnchorPositionTicks = Math.Max(0L, positionTicks);
        GroupIsPaused = isPaused;
        AnchorUpdatedUtc = nowUtc;
    }
}

/// <summary>
/// Declarative outbound command kinds emitted by <see cref="SyncDecisionEngine"/>.
/// </summary>
public enum SyncActionKind
{
    PlayMedia = 0,
    Pause = 1,
    Unpause = 2,
    Seek = 3,
    Toast = 4,
}

/// <summary>
/// Declarative outbound command to be executed against <c>ISessionManager</c>.
/// </summary>
public sealed record SyncAction(
    SyncActionKind Kind,
    string TargetSessionId,
    Guid[]? PlayItemIds = null,
    long? PositionTicks = null,
    string? ToastHeader = null,
    string? ToastText = null,
    int ToastTimeoutMs = 5000,
    bool DoublePulseToast = false,
    int DelayMs = 0);
