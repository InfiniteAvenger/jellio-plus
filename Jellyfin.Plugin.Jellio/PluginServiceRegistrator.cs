using Jellyfin.Plugin.Jellio.Playback;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Jellio;

/// <summary>Registers Jellio services with the Jellyfin host.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PlaybackTracker>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PlaybackTracker>());
    }
}
