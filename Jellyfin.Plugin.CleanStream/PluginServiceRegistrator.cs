using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using Jellyfin.Plugin.CleanStream.Probe;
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
        serviceCollection.AddTransient<Api.CleanStreamController>();
        serviceCollection.AddScoped<PlaybackInfoProbe>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<PlaybackInfoProbe>());
        serviceCollection.AddTransient<IStartupFilter, DeliveryMeterStartupFilter>();
    }
}
