using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ViceBladeSync.PreRoll;

/// <summary>
/// Extracts the embedded 1080p ViceBladeSync cinema card, renders a universally Direct-Playable
/// 4-second H.264/AAC MP4 bumper via Jellyfin's FFmpeg, registers it as a hidden standalone
/// <see cref="Video"/> item in Jellyfin's database (without creating any Home Screen library),
/// and tracks per-video watch-window cooldowns.
/// </summary>
public sealed class PreRollAssetService
{
    private const string CardResourceSuffix = ".Assets.preroll-card.png";
    private const string CardFileName = "vicebladesync-preroll-card.png";
    private const string VideoFileName = "vicebladesync-preroll-v1.mp4";

    private readonly IApplicationPaths _appPaths;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IDirectoryService _directoryService;
    private readonly ILogger<PreRollAssetService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _shownHistory = new(StringComparer.OrdinalIgnoreCase);

    private Guid? _prerollItemId;
    private string? _prerollVideoPath;

    public PreRollAssetService(
        IApplicationPaths appPaths,
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        IDirectoryService directoryService,
        ILogger<PreRollAssetService> logger)
    {
        _appPaths = appPaths;
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _directoryService = directoryService;
        _logger = logger;
    }

    public Guid? PreRollItemId => _prerollItemId;

    public string? PreRollVideoPath => _prerollVideoPath;

    /// <summary>
    /// Returns a value indicating whether <paramref name="itemId"/> equals the registered pre-roll bumper ID.
    /// </summary>
    public bool IsPreRollItem(Guid? itemId) =>
        itemId.HasValue && _prerollItemId.HasValue && itemId.Value == _prerollItemId.Value;

    /// <summary>
    /// Checks whether the pre-roll bumper is eligible to play for <paramref name="targetVideoId"/>
    /// within the configured cooldown window, and atomically records it as shown if <paramref name="markShown"/> is true.
    /// </summary>
    public bool ShouldPlayPreRoll(Guid targetVideoId, int cooldownHours, DateTimeOffset nowUtc, bool markShown)
    {
        if (IsPreRollItem(targetVideoId))
        {
            return false;
        }

        var key = targetVideoId.ToString("N");
        var cooldown = TimeSpan.FromHours(Math.Max(1, cooldownHours));

        if (_shownHistory.TryGetValue(key, out var lastShown) && (nowUtc - lastShown) < cooldown)
        {
            return false;
        }

        if (markShown)
        {
            _shownHistory[key] = nowUtc;
        }

        return true;
    }

    /// <summary>
    /// Ensures the 4-second 1080p MP4 exists on disk and is registered as a hidden <see cref="Video"/> in Jellyfin.
    /// </summary>
    public async Task<(Guid? ItemId, string? Path)> EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_prerollItemId.HasValue && !string.IsNullOrEmpty(_prerollVideoPath) && File.Exists(_prerollVideoPath))
        {
            return (_prerollItemId, _prerollVideoPath);
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_prerollItemId.HasValue && !string.IsNullOrEmpty(_prerollVideoPath) && File.Exists(_prerollVideoPath))
            {
                return (_prerollItemId, _prerollVideoPath);
            }

            var mediaDir = Path.Combine(_appPaths.DataPath, "vicebladesync");
            Directory.CreateDirectory(mediaDir);

            var cardPath = Path.Combine(mediaDir, CardFileName);
            var mp4Path = Path.Combine(mediaDir, VideoFileName);

            if (!await ExtractEmbeddedCardAsync(cardPath, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("ViceBladeSync embedded pre-roll card resource not found; skipping pre-roll MP4 generation.");
                return (null, null);
            }

            if (!File.Exists(mp4Path) || new FileInfo(mp4Path).Length < 4096)
            {
                var rendered = await RenderMp4WithFfmpegAsync(cardPath, mp4Path, cancellationToken).ConfigureAwait(false);
                if (!rendered)
                {
                    return (null, null);
                }
            }

            var existing = _libraryManager.FindByPath(mp4Path, isFolder: false) as Video;
            if (existing is null)
            {
                var id = _libraryManager.GetNewItemId(mp4Path, typeof(Video));
                existing = _libraryManager.GetItemById(id) as Video;
                if (existing is null)
                {
                    existing = new Video
                    {
                        Id = id,
                        Name = "ViceBladeSync Synchronized Playback",
                        Path = mp4Path,
                        Container = "mp4",
                        Width = 1920,
                        Height = 1080,
                        RunTimeTicks = TimeSpan.FromSeconds(4).Ticks,
                        DateCreated = DateTime.UtcNow,
                        DateModified = DateTime.UtcNow,
                    };

                    _libraryManager.CreateItem(existing, parent: null);
                    _logger.LogInformation("Registered hidden ViceBladeSync pre-roll item {ItemId} at {Path}", existing.Id, mp4Path);
                }
            }

            try
            {
                var refreshOpts = new MetadataRefreshOptions(_directoryService)
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.None,
                    ReplaceAllMetadata = false,
                };
                await existing.RefreshMetadata(refreshOpts, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Non-fatal metadata refresh warning on ViceBladeSync pre-roll item.");
            }

            _prerollItemId = existing.Id;
            _prerollVideoPath = mp4Path;
            return (_prerollItemId, _prerollVideoPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize ViceBladeSync cinema pre-roll asset.");
            return (null, null);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<bool> ExtractEmbeddedCardAsync(string destinationPath, CancellationToken cancellationToken)
    {
        var asm = typeof(PreRollAssetService).Assembly;
        string? resName = null;
        foreach (var candidate in asm.GetManifestResourceNames())
        {
            if (candidate.EndsWith(CardResourceSuffix, StringComparison.OrdinalIgnoreCase))
            {
                resName = candidate;
                break;
            }
        }

        if (resName is null)
        {
            return false;
        }

        await using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
        {
            return false;
        }

        await using var outFile = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        await stream.CopyToAsync(outFile, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RenderMp4WithFfmpegAsync(string cardPath, string mp4Path, CancellationToken cancellationToken)
    {
        var ffmpeg = !string.IsNullOrWhiteSpace(_mediaEncoder.EncoderPath) && File.Exists(_mediaEncoder.EncoderPath)
            ? _mediaEncoder.EncoderPath
            : "/usr/lib/jellyfin-ffmpeg/ffmpeg";

        if (!File.Exists(ffmpeg))
        {
            ffmpeg = "ffmpeg";
        }

        var vf = "scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,format=yuv420p,fade=t=in:st=0:d=0.55,fade=t=out:st=3.25:d=0.75";

        // Attempt 1: Subtle warm cinema A-major fifth harmonic swell + fade
        var chordArgs =
            $"-y -loop 1 -framerate 30 -t 4 -i \"{cardPath}\" " +
            "-f lavfi -t 4 -i \"sine=frequency=220:sample_rate=48000\" " +
            "-f lavfi -t 4 -i \"sine=frequency=330:sample_rate=48000\" " +
            $"-filter_complex \"[0:v]{vf}[v];[1:a][2:a]amix=inputs=2:weights=1 0.7,volume=0.05,afade=t=in:st=0:d=0.8,afade=t=out:st=2.7:d=1.3,aformat=channel_layouts=stereo[a]\" " +
            "-map \"[v]\" -map \"[a]\" -c:v libx264 -preset veryfast -profile:v high -level:v 4.0 -pix_fmt yuv420p -r 30 -g 30 " +
            $"-c:a aac -b:a 128k -ar 48000 -movflags +faststart -shortest \"{mp4Path}\"";

        if (await RunProcessAsync(ffmpeg, chordArgs, cancellationToken).ConfigureAwait(false) && File.Exists(mp4Path))
        {
            _logger.LogInformation("Generated 4s 1080p ViceBladeSync cinema pre-roll MP4 at {Path}", mp4Path);
            return true;
        }

        // Fallback: silent stereo AAC audio track
        var silentArgs =
            $"-y -loop 1 -framerate 30 -t 4 -i \"{cardPath}\" " +
            "-f lavfi -t 4 -i \"anullsrc=channel_layout=stereo:sample_rate=48000\" " +
            $"-vf \"{vf}\" -c:v libx264 -preset veryfast -profile:v high -level:v 4.0 -pix_fmt yuv420p -r 30 -g 30 " +
            $"-c:a aac -b:a 128k -ar 48000 -movflags +faststart -shortest \"{mp4Path}\"";

        var ok = await RunProcessAsync(ffmpeg, silentArgs, cancellationToken).ConfigureAwait(false) && File.Exists(mp4Path);
        if (ok)
        {
            _logger.LogInformation("Generated 4s 1080p ViceBladeSync silent cinema pre-roll MP4 at {Path}", mp4Path);
        }
        else
        {
            _logger.LogWarning("FFmpeg failed to generate ViceBladeSync pre-roll MP4 using binary {Ffmpeg}", ffmpeg);
        }

        return ok;
    }

    private static async Task<bool> RunProcessAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            if (!proc.Start())
            {
                return false;
            }

            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(proc.WaitForExitAsync(cancellationToken), stderrTask, stdoutTask).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
