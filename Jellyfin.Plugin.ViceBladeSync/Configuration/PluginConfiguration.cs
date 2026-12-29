using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ViceBladeSync.Configuration;

/// <summary>
/// Persisted configuration for the ViceBladeSync plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether ViceBladeSync orchestration is globally enabled.
    /// </summary>
    public bool EnableSync { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether two or more sessions playing the same media item
    /// within <see cref="AutoSyncMaxPositionDeltaSeconds"/> automatically form or join a sync group.
    /// </summary>
    public bool EnableAutoSyncWithinOneMinute { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum playback position difference (in seconds) within which concurrent
    /// sessions playing the same media item auto-enable syncing. Defaults to 60 seconds.
    /// </summary>
    public int AutoSyncMaxPositionDeltaSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets a value indicating whether distinct device sessions belonging to the same
    /// Jellyfin user account can sync together.
    /// </summary>
    public bool AllowSameUserMultiDeviceSync { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether any group participant can pause, unpause, and seek
    /// for the entire group (when false, only the group initiator mirrors transport controls).
    /// </summary>
    public bool AnyoneCanControlPlayback { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the 4-second 1080p ViceBladeSync cinema pre-roll
    /// bumper should play via IIntroProvider once per video watch window.
    /// </summary>
    public bool EnablePreRollBumper { get; set; } = true;

    /// <summary>
    /// Gets or sets the number of hours before the ViceBladeSync pre-roll bumper can be shown
    /// again for the same user and media item.
    /// </summary>
    public int PreRollCooldownHours { get; set; } = 12;

    /// <summary>
    /// Gets or sets a value indicating whether zero-glitch SendMessageCommand toast notifications
    /// are sent on sync join, barrier alignment, and member dropout.
    /// </summary>
    public bool EnableToastNotifications { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether routine remote pause/unpause/seek actions also
    /// emit on-screen toast notifications.
    /// </summary>
    public bool NotifyOnTransportEvents { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether critical alerts (such as member dropout) are pulsed
    /// twice on Android TV sessions to overcome brief native Android system toast durations.
    /// </summary>
    public bool DoublePulseAndroidTvToasts { get; set; } = true;

    /// <summary>
    /// Gets or sets the drift threshold (in seconds) beyond which a lagging session receives
    /// an automatic corrective seek. Defaults to 4.0 seconds.
    /// </summary>
    public double DriftThresholdSeconds { get; set; } = 4.0;

    /// <summary>
    /// Gets or sets the per-session cooldown (in seconds) enforced after a corrective seek
    /// to prevent I-frame snapping from triggering seek death spirals. Defaults to 15 seconds.
    /// </summary>
    public int CorrectiveSeekCooldownSeconds { get; set; } = 15;

    /// <summary>
    /// Gets or sets the maximum duration (in seconds) a barrier start waits for all sessions
    /// to confirm paused readiness before releasing synced playback. Defaults to 12 seconds.
    /// </summary>
    public int BarrierTimeoutSeconds { get; set; } = 12;

    /// <summary>
    /// Gets or sets a value indicating whether sessions that defer processing an initial Play command
    /// (such as unfocused browser tabs) are watched for their first play time index notification and
    /// automatically re-sent start at the updated group timestamp for just that device.
    /// </summary>
    public bool EnableDeferredPlayWatch { get; set; } = true;

    /// <summary>
    /// Gets or sets how many minutes a deferred initial-play watch stays active waiting for an
    /// unfocused device/tab to gain focus and emit its first play time index notification. Defaults to 30 minutes.
    /// </summary>
    public int DeferredPlayWatchTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// Gets or sets the suppression window duration (in seconds) used to absorb stale in-flight
    /// progress ticks and keyframe snaps after plugin-issued commands. Defaults to 5.0 seconds.
    /// </summary>
    public double CommandSuppressionSeconds { get; set; } = 5.0;

    /// <summary>
    /// Gets or sets how many minutes Auto-Sync is snoozed when a session manually breaks out of sync.
    /// </summary>
    public int AutoSyncSnoozeMinutes { get; set; } = 30;

    /// <summary>
    /// Gets or sets optional default opt-in Jellyfin user IDs (serialized GUID strings).
    /// </summary>
    public string[] DefaultOptInUserIds { get; set; } = Array.Empty<string>();
}
