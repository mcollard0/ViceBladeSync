using System;
using System.Collections.Generic;
using Jellyfin.Plugin.ViceBladeSync.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.ViceBladeSync;

/// <summary>
/// Main entry point for the ViceBladeSync Jellyfin server plugin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Stable plugin GUID shared between server manifest and configuration page JS.
    /// </summary>
    public static readonly Guid PluginGuid = Guid.Parse("b8c4e36f-7f9a-4d3e-9a2d-61b8d2f40e91");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "ViceBladeSync";

    public override string Description =>
        "Server-side playback synchronizer across Android TV, Web, Desktop, Android Mobile, and iOS via ISessionManager orchestration.";

    public override Guid Id => PluginGuid;

    public IEnumerable<PluginPageInfo> GetPages()
    {
        var ns = GetType().Namespace;
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "ViceBladeSync",
                EmbeddedResourcePath = $"{ns}.Configuration.configPage.html",
                EnableInMainMenu = true,
                MenuSection = "server",
                MenuIcon = "sync",
            },
        };
    }
}
