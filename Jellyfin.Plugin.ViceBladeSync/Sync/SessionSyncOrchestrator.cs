using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ViceBladeSync.PreRoll;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ViceBladeSync.Sync;

/// <summary>
/// Background hosted service subscribing to <see cref="ISessionManager"/> lifecycle events,
/// warming up the hidden 1080p cinema pre-roll MP4, and running the 1-second sync watchdog.
/// </summary>
public sealed class SessionSyncOrchestrator : BackgroundService
{
    private readonly ISessionManager _sessionManager;
    private readonly SyncGroupManager _syncGroupManager;
    private readonly PreRollAssetService _preRollAssets;
    private readonly ILogger<SessionSyncOrchestrator> _logger;

    public SessionSyncOrchestrator(
        ISessionManager sessionManager,
        SyncGroupManager syncGroupManager,
        PreRollAssetService preRollAssets,
        ILogger<SessionSyncOrchestrator> logger)
    {
        _sessionManager = sessionManager;
        _syncGroupManager = syncGroupManager;
        _preRollAssets = preRollAssets;
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _sessionManager.SessionEnded += OnSessionEnded;

        _logger.LogInformation("ViceBladeSync SessionSyncOrchestrator hooked into ISessionManager.");
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _sessionManager.SessionEnded -= OnSessionEnded;

        _logger.LogInformation("ViceBladeSync SessionSyncOrchestrator unhooked from ISessionManager.");
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Warm up the 4s 1080p pre-roll MP4 shortly after server startup without blocking boot.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), stoppingToken).ConfigureAwait(false);
                    await _preRollAssets.EnsureInitializedAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ViceBladeSync pre-roll warm-up encountered an error.");
                }
            },
            stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _syncGroupManager.RunWatchdogTickAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error in ViceBladeSync watchdog tick.");
            }
        }
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Session is null)
        {
            return;
        }

        var snap = SyncGroupManager.ToSnapshot(e.Session, e.PlaybackPositionTicks, e.IsPaused);
        if (snap is null)
        {
            return;
        }

        // Override NowPlayingItemId from event Item if SessionInfo hasn't populated NowPlayingItem yet
        if (snap.NowPlayingItemId is null && e.Item is not null)
        {
            snap = snap with { NowPlayingItemId = e.Item.Id, NowPlayingItemName = e.Item.Name };
        }

        RunGuarded("PlaybackStart", () => _syncGroupManager.HandlePlaybackEventAsync(snap, isStartEvent: true, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // Crucial Jellyfin 12.4 guard: ignore server-synthesized 1s automatic progress interpolation ticks!
        if (e.IsAutomated || e.Session is null)
        {
            return;
        }

        var snap = SyncGroupManager.ToSnapshot(e.Session, e.PlaybackPositionTicks, e.IsPaused);
        if (snap is null)
        {
            return;
        }

        if (snap.NowPlayingItemId is null && e.Item is not null)
        {
            snap = snap with { NowPlayingItemId = e.Item.Id, NowPlayingItemName = e.Item.Name };
        }

        RunGuarded("PlaybackProgress", () => _syncGroupManager.HandlePlaybackEventAsync(snap, isStartEvent: false, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        var sid = e.Session?.Id;
        if (string.IsNullOrEmpty(sid))
        {
            return;
        }

        var itemId = e.Item?.Id ?? e.Session?.NowPlayingItem?.Id;
        RunGuarded("PlaybackStopped", () => _syncGroupManager.HandlePlaybackStoppedOrEndedAsync(sid, itemId, "stopped playback", DateTimeOffset.UtcNow, CancellationToken.None));
    }

    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        var sid = e.SessionInfo?.Id;
        if (string.IsNullOrEmpty(sid))
        {
            return;
        }

        RunGuarded("SessionEnded", () => _syncGroupManager.HandlePlaybackStoppedOrEndedAsync(sid, null, "session ended", DateTimeOffset.UtcNow, CancellationToken.None));
    }

    private void RunGuarded(string what, Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ViceBladeSync failed handling {Event}.", what);
            }
        });
    }
}
