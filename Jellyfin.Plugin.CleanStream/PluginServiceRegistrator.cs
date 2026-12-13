using Campground.Shared.Injection;
using Campground.Shared.Registry;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.CleanStream.Web;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using Jellyfin.Plugin.CleanStream.Probe;
using Jellyfin.Plugin.CleanStream.Streams;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.CleanStream;

/// <summary>Registers CleanStream's hooks with Jellyfin's web host.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ProbeLog>();
        serviceCollection.AddHostedService<CampgroundWiring>();
        serviceCollection.AddScoped<IEventConsumer<UserDeletedEventArgs>, CampgroundUserDeleted>();
        serviceCollection.AddHostedService<SessionWatcher>();
        serviceCollection.AddSingleton<IncidentService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<IncidentService>());
        serviceCollection.AddScoped<PlaybackInfoProbe>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<PlaybackInfoProbe>());
        serviceCollection.AddTransient<IStartupFilter, DeliveryMeterStartupFilter>();

        // The web script goes in through the shared injector, so CleanStream and Bonfire never both rewrite
        // index.html (rule 4 of Campground.Shared). The script asks client/config before it does anything.
        serviceCollection.AddCampgroundInjection(PluginIds.CleanStream, new ScriptRegistration(PluginIds.CleanStream, WebScript.Path, WebScript.Version));

        // Jellyfin registers its own services before the plugins' (ApplicationHost.cs, 12.0–12.4), so this wraps the
        // transcode manager every HLS and progressive stream goes through.
        ServiceDecorator.Decorate<ITranscodeManager>(serviceCollection, (sp, inner) => new TranscodeManagerWrapper(
            inner,
            sp.GetRequiredService<ProbeLog>().Write,
            () => Plugin.Instance?.Configuration,
            (id, ct) => UserScope.IsManagedAsync(id, ct),
            sp.GetService<ILogger<TranscodeManagerWrapper>>()));
        serviceCollection.AddTransient<IStartupFilter, MasterPlaylistStartupFilter>();
        serviceCollection.AddHostedService<StepPinger>();
    }
}
