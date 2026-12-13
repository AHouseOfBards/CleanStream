using System.Collections.Concurrent;
using Campground.Shared.Contracts;

namespace Jellyfin.Plugin.CleanStream;

/// <summary>
/// "Only manage these users" (decisions I7, I9, I10). Watching and incident capture cover everyone; anything that
/// changes playback asks <see cref="IsManagedAsync(Guid, CancellationToken)"/> first. A Bonfire profile follows its main
/// account, which Bonfire reports through Campground.Shared; without Bonfire every user is their own main account.
/// </summary>
public static class UserScope
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<Guid, (Guid Main, DateTime Until)> MainCache = new();

    /// <summary>
    /// The configured list. <c>null</c> when it is empty, which manages nobody. A list with entries but none that parse is
    /// an empty set, so a typo manages nobody too.
    /// </summary>
    public static HashSet<Guid>? Parse(IEnumerable<string>? configured)
    {
        var entries = (configured ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (entries.Count == 0)
        {
            return null;
        }

        var ids = new HashSet<Guid>();
        foreach (var s in entries)
        {
            if (Guid.TryParse(s.Trim(), out var g) && g != Guid.Empty)
            {
                ids.Add(g);
            }
        }

        return ids;
    }

    /// <summary>Whether CleanStream may act on this user's playback, from the saved settings.</summary>
    public static Task<bool> IsManagedAsync(Guid userId, CancellationToken ct = default)
        => IsManagedAsync(userId, Parse(Plugin.Instance?.Configuration.ManagedUserIds), CachedMainAccountAsync, ct);

    /// <summary>The rule itself, with the list and the main-account lookup passed in.</summary>
    public static async Task<bool> IsManagedAsync(Guid userId, HashSet<Guid>? list, Func<Guid, CancellationToken, Task<Guid>> mainAccountOf, CancellationToken ct)
    {
        // Nobody ticked means nobody (owner, 2026-12-12): the list is a beta gate, so an empty one keeps CleanStream
        // out of everyone's playback rather than in it.
        if (list is null || userId == Guid.Empty || list.Count == 0)
        {
            return false;
        }

        if (list.Contains(userId))
        {
            return true;
        }

        Guid main;
        try
        {
            main = await mainAccountOf(userId, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Fails closed for acting: an unknown profile gets stock Jellyfin.
            return false;
        }

        return main != userId && list.Contains(main);
    }

    /// <summary>The main account through Bonfire, cached; the user themself when Bonfire is missing or slow.</summary>
    public static async Task<Guid> CachedMainAccountAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (MainCache.TryGetValue(userId, out var hit) && hit.Until > now)
        {
            return hit.Main;
        }

        var household = await HouseholdClient.GetAsync(userId, ct: ct).ConfigureAwait(false);
        var main = household.MainUserId == Guid.Empty ? userId : household.MainUserId;

        // Only a real answer is kept: a household of one may just mean Bonfire was slow this time.
        if (household.FromProvider)
        {
            MainCache[userId] = (main, now + CacheFor);
        }

        return main;
    }
}
