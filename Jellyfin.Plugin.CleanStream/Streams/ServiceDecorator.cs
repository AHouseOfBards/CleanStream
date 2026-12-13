using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>Puts a wrapper in front of a singleton Jellyfin registered before the plugins (ApplicationHost.cs, 12.x).</summary>
public static class ServiceDecorator
{
    /// <summary>
    /// Replaces the last registration of <typeparamref name="TService"/> with <paramref name="wrap"/> around it. Leaves
    /// everything alone, and returns false, when there is no singleton to wrap. If building the wrapper throws, Jellyfin
    /// gets its own service.
    /// </summary>
    public static bool Decorate<TService>(IServiceCollection services, Func<IServiceProvider, TService, TService> wrap)
        where TService : class
    {
        var original = services.LastOrDefault(d => d.ServiceType == typeof(TService));
        if (original is null || original.Lifetime != ServiceLifetime.Singleton || original.IsKeyedService)
        {
            return false;
        }

        Func<IServiceProvider, TService> make;
        if (original.ImplementationInstance is TService instance)
        {
            make = _ => instance;
        }
        else if (original.ImplementationFactory is { } factory)
        {
            make = sp => (TService)factory(sp);
        }
        else if (original.ImplementationType is { } type)
        {
            make = sp => (TService)ActivatorUtilities.CreateInstance(sp, type);
        }
        else
        {
            return false;
        }

        services.Remove(original);
        services.AddSingleton(sp =>
        {
            var inner = make(sp);
            try
            {
                return wrap(sp, inner);
            }
            catch (Exception)
            {
                return inner;
            }
        });
        return true;
    }
}
