using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ViceBladeSync.PreRoll;

/// <summary>
/// Injects the 4-second 1080p ViceBladeSync cinema pre-roll bumper before a video starts when
/// ViceBladeSync synchronization is engaging for that media item (at most once per video watch window).
/// </summary>
public sealed class ViceBladeIntroProvider : IIntroProvider
{
    private readonly PreRollAssetService _preRollAssets;
    private readonly SyncGroupManager _syncGroupManager;
    private readonly ILogger<ViceBladeIntroProvider> _logger;

    public ViceBladeIntroProvider(
        PreRollAssetService preRollAssets,
        SyncGroupManager syncGroupManager,
        ILogger<ViceBladeIntroProvider> logger)
    {
        _preRollAssets = preRollAssets;
        _syncGroupManager = syncGroupManager;
        _logger = logger;
    }

    public string Name => "ViceBladeSync Cinema Pre-Roll";

    public async Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.EnableSync || !config.EnablePreRollBumper)
        {
            return Array.Empty<IntroInfo>();
        }

        if (item is not Video || _preRollAssets.IsPreRollItem(item.Id))
        {
            return Array.Empty<IntroInfo>();
        }

        var nowUtc = DateTimeOffset.UtcNow;
        if (!_syncGroupManager.WillTriggerOrJoinSyncForIntro(item.Id, item.Name, user.Id, user.Username, nowUtc))
        {
            return Array.Empty<IntroInfo>();
        }

        if (!_preRollAssets.ShouldPlayPreRoll(item.Id, config.PreRollCooldownHours, nowUtc, markShown: false))
        {
            return Array.Empty<IntroInfo>();
        }

        var (prerollId, prerollPath) = await _preRollAssets.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        if (!prerollId.HasValue || string.IsNullOrEmpty(prerollPath))
        {
            return Array.Empty<IntroInfo>();
        }

        if (!_preRollAssets.ShouldPlayPreRoll(item.Id, config.PreRollCooldownHours, nowUtc, markShown: true))
        {
            return Array.Empty<IntroInfo>();
        }

        await _syncGroupManager.NotifyIncomingPreRollJoinAsync(item.Id, item.Name, user.Username, nowUtc).ConfigureAwait(false);

        _logger.LogInformation(
            "Injecting ViceBladeSync 4s pre-roll bumper {PreRollId} before '{ItemName}' ({ItemId}) for user {User}",
            prerollId.Value,
            item.Name,
            item.Id,
            user.Username);

        return new[]
        {
            new IntroInfo
            {
                ItemId = prerollId.Value,
                Path = prerollPath,
            },
        };
    }
}
