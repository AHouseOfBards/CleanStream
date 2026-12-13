using Campground.Shared.Registry;
using Campground.Shared.Storage;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.CleanStream.Probe;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CleanStream;

/// <summary>
/// Hooks CleanStream into Campground.Shared at start: paths, Jellyfin 12's in-process restart (so the old plugin can
/// unload), and removing a deleted user from the probe log. Fails open: nothing here may stop Jellyfin starting.
/// </summary>
public sealed class CampgroundWiring : IHostedService
{
    private readonly IApplicationPaths _paths;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IUserManager _users;
    private readonly ProbeLog _log;
    private readonly ILogger<CampgroundWiring> _logger;

    public CampgroundWiring(IApplicationPaths paths, IHostApplicationLifetime lifetime, IUserManager users, ProbeLog log, ILogger<CampgroundWiring> logger)
    {
        _paths = paths;
        _lifetime = lifetime;
        _users = users;
        _log = log;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            CampgroundPaths.Initialize(_paths);
            CampgroundLifetime.Register(PluginIds.CleanStream, _lifetime);

            // The id alone: by the time another plugin's consumer runs this, the user is gone and so is the name.
            // CampgroundUserDeleted removes by name as well.
            UserDataCleanup.Register(PluginIds.CleanStream, (id, _) =>
            {
                _log.RemoveUser(id, null);
                return Task.CompletedTask;
            });

            // Off the start path: reading two weeks of logs must not delay Jellyfin.
            _ = Task.Run(StartupFilesAsync, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CleanStream: Campground start-up wiring failed; carrying on without it");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task StartupFilesAsync()
    {
        try
        {
            // Logs from 0.1–0.2 hold addresses in clear; hash them once the shared key folder is known.
            if (ProbeLog.Config?.StoreRealAddresses != true && ProbeLog.Folder is { } folder)
            {
                var n = ProbeLogFiles.ProtectAddresses(folder, Addresses.ServerHash);
                if (n > 0)
                {
                    _logger.LogInformation("CleanStream: hashed the addresses in {Count} older probe log lines", n);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CleanStream: couldn't hash the addresses in older probe logs; trying again at the next start");
        }

        await SweepAsync().ConfigureAwait(false);
    }

    private async Task SweepAsync()
    {
        try
        {
            var ids = ProbeLog.Folder is { } folder ? ProbeLogFiles.UserIds(folder) : Array.Empty<Guid>();
            var failed = await UserDataCleanup.SweepAsync(PluginIds.CleanStream, ids, id => _users.GetUserById(id) is not null, _lifetime.ApplicationStopping).ConfigureAwait(false);
            if (failed.Count > 0)
            {
                _logger.LogWarning("CleanStream: couldn't remove {Count} deleted users from the probe log; trying again at the next start", failed.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CleanStream: the deleted-user sweep failed; trying again at the next start");
        }
    }
}

/// <summary>Removes a deleted user from the probe log, by id and by name, then runs the shared clean-up.</summary>
public sealed class CampgroundUserDeleted : IEventConsumer<UserDeletedEventArgs>
{
    private readonly ProbeLog _log;
    private readonly ILogger<CampgroundUserDeleted> _logger;

    public CampgroundUserDeleted(ProbeLog log, ILogger<CampgroundUserDeleted> logger)
    {
        _log = log;
        _logger = logger;
    }

    public async Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        var user = eventArgs.Argument;
        try
        {
            // The name is known only here; lines written before userId was recorded have nothing else.
            _log.RemoveUser(user.Id, user.Username);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CleanStream: couldn't remove a deleted user from the probe log yet");
        }

        await UserDataCleanup.RunAsync(user.Id).ConfigureAwait(false);
    }
}
