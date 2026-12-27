using Jellyfin.Plugin.ViceBladeSync.PreRoll;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ViceBladeSync;

/// <summary>
/// Registers ViceBladeSync services, intro provider, and hosted orchestrator into Jellyfin DI.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PreRollAssetService>();
        serviceCollection.AddSingleton<SyncDecisionEngine>();
        serviceCollection.AddSingleton<SyncGroupManager>();
        serviceCollection.AddSingleton<IIntroProvider, ViceBladeIntroProvider>();
        serviceCollection.AddHostedService<SessionSyncOrchestrator>();
    }
}
