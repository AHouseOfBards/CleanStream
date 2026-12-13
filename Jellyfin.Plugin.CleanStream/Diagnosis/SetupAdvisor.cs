using System.Globalization;
using System.Text.Json.Nodes;
using Campground.Shared.Setup;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// CleanStream's own setup checks (design 5.1, decisions C1 and C5), shown with the shared Campground ones. Each is
/// pure: it's given the facts and says what it sees. CleanStream never changes a Jellyfin setting; it says what to
/// change and where.
/// </summary>
internal static class SetupAdvisor
{
    /// <summary>Storage incidents on one drive in a day before the drive is called out.</summary>
    public const int DriveTroubleCount = 3;

    public static SetupCheck Mode(CleanStreamMode mode) => mode == CleanStreamMode.Off
        ? new("cs-mode", CheckLevel.Warning, "CleanStream is off", "Nothing is recorded and nothing is checked. Set Mode to Watch only under Settings.")
        : new("cs-mode", CheckLevel.Ok, mode == CleanStreamMode.WatchOnly ? "Watching only" : "On", mode == CleanStreamMode.WatchOnly ? "CleanStream records what it sees and changes nothing." : "CleanStream may act on playback for the users it manages.");

    /// <summary>
    /// Other installed copies of this plugin id, as (name, version, active). An old BetterPlay that's still active takes
    /// the settings: Jellyfin hands the settings page the first copy that has an instance (PluginManager.GetPlugin, 12.2).
    /// </summary>
    public static SetupCheck OldCopies(IEnumerable<(string Name, string Version, bool Active)> others)
    {
        var active = others.Where(o => o.Active).Select(o => $"{o.Name} {o.Version}").ToList();
        return active.Count == 0
            ? new("cs-old-copies", CheckLevel.Ok, "No old copies", "No other copy of CleanStream or BetterPlay is running.")
            : new("cs-old-copies", CheckLevel.Problem, "An old copy is still running",
                $"{string.Join(", ", active)} is still installed and running. CleanStream's settings are being saved into it, so they have no effect. Uninstall it under Dashboard > Plugins, restart Jellyfin, then set CleanStream's settings again.");
    }

    public static SetupCheck ProxyTraffic(bool forwardedFromLoopbackSeen, int knownProxies) => forwardedFromLoopbackSeen && knownProxies == 0
        ? new("cs-proxy-traffic", CheckLevel.Problem, "Remote viewers look like they're at home",
            "Video requests arrive from a proxy on this machine (127.0.0.1) carrying the viewer's address, but Known proxies is empty, so Jellyfin treats every remote viewer as home and its remote limits never apply. Add 127.0.0.1 under Dashboard > Networking > Known proxies, then restart Jellyfin: it reads that list only at start.")
        : new("cs-proxy-traffic", CheckLevel.Ok, "Viewers' addresses are read correctly", knownProxies > 0 ? "Known proxies is set." : "No proxy traffic seen.");

    public static SetupCheck Recording(bool playbackInfo, bool reports, bool delivery)
    {
        var off = new List<string>();
        if (!reports)
        {
            off.Add("playback reports");
        }

        if (!delivery)
        {
            off.Add("video delivery timing");
        }

        if (!playbackInfo)
        {
            off.Add("play requests");
        }

        return off.Count == 0
            ? new("cs-recording", CheckLevel.Ok, "Recording everything incidents need", "Play requests, playback reports and video delivery are recorded.")
            : new("cs-recording", CheckLevel.Warning, "Incident capture is missing data",
                $"Recording of {string.Join(" and ", off)} is off, so stalls, slow reads and failed starts can't all be found. Turn it back on under Settings.");
    }

    public static SetupCheck ManagedUsers(CleanStreamMode mode, IReadOnlyCollection<string> configured, HashSet<Guid>? parsed, Func<Guid, string?> nameOf)
    {
        var entries = configured.Count(s => !string.IsNullOrWhiteSpace(s));
        var ignored = entries - (parsed?.Count ?? 0);
        if (parsed is not null && ignored > 0)
        {
            return new("cs-managed-users", CheckLevel.Warning, "Some managed users aren't user ids",
                $"{ignored} of the {entries} entries under Only manage these users aren't Jellyfin user ids and are ignored. Pick the users again under Settings.");
        }

        if (parsed is null)
        {
            return mode == CleanStreamMode.On
                ? new("cs-managed-users", CheckLevel.Warning, "Nobody is managed yet", "Mode is On, but nobody is ticked under Only manage these users, so nothing changes for anyone. Tick users under Settings.")
                : new("cs-managed-users", CheckLevel.Ok, "Nobody is managed yet", "Nobody is ticked under Only manage these users. Watching and incidents still cover everyone.");
        }

        var names = parsed.Select(id => nameOf(id) ?? "a deleted user").OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase);
        return new("cs-managed-users", CheckLevel.Ok, $"Managing {parsed.Count} user{(parsed.Count == 1 ? string.Empty : "s")}",
            string.Join(", ", names) + ". Bonfire profiles follow their main account. Everyone else gets Jellyfin as it is.");
    }

    /// <summary>A drive with several storage incidents in the last day (design 4.7: a failing disk stands out).</summary>
    public static SetupCheck DriveTrouble(IEnumerable<JsonObject> incidents, DateTime nowUtc)
    {
        var bad = incidents
            .Where(i => Ev.Str(i, "cause") == IncidentDetector.Causes.Storage && Ev.Str(i, "drive") is not null
                        && DateTime.TryParse(Ev.Str(i, "at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) && at.ToUniversalTime() >= nowUtc.AddDays(-1))
            .GroupBy(i => Ev.Str(i, "drive")!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= DriveTroubleCount)
            .OrderByDescending(g => g.Count())
            .ToList();
        if (bad.Count == 0)
        {
            return new("cs-drives", CheckLevel.Ok, "No drive stands out", "No drive was slow to read often enough in the last day to point at.");
        }

        var lines = bad.Select(g =>
        {
            var libs = g.Select(i => Ev.Str(i, "library")).OfType<string>().Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            return $"{g.Key} was slow to read {g.Count()} times" + (libs.Count > 0 ? $" ({string.Join(", ", libs)})" : string.Empty);
        });
        return new("cs-drives", CheckLevel.Warning, bad.Count == 1 ? $"Drive {bad[0].Key} is struggling" : "Some drives are struggling",
            string.Join("; ", lines) + " in the last day. Check the drive's health (SMART), its free space and its cable or share. Incidents lists each one.");
    }

    public static SetupCheck? Throttling(bool enabled, int delaySeconds) => enabled
        ? new("cs-throttling", CheckLevel.Info, "Throttle transcodes is on",
            $"Jellyfin pauses the encoder once it's {delaySeconds} s ahead. A slow piece of video right after a pause can be the encoder waking up rather than the disk, so a few slow reads on a healthy drive may come from this.")
        : null;

    public static SetupCheck? SegmentDeletion(bool enabled, int keepSeconds) => enabled
        ? new("cs-segment-deletion", CheckLevel.Info, "Old video pieces are deleted",
            $"Jellyfin deletes encoded pieces after {keepSeconds} s, so rewinding further back re-encodes. Turn off Delete segments under Dashboard > Playback > Streaming if rewinds are slow.")
        : null;

    public static SetupCheck? RemoteLimit(int bitsPerSecond) => bitsPerSecond > 0
        ? new("cs-remote-limit", CheckLevel.Info, "Remote streams are capped",
            $"Jellyfin caps each remote stream at {bitsPerSecond / 1e6:0.#} Mbps. CleanStream never goes above it.")
        : null;

    /// <summary>Plugins that touch the same things, and what CleanStream does about each (decision C5).</summary>
    public static IEnumerable<SetupCheck> OtherPlugins(IEnumerable<string> names)
    {
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var n = name.ToLowerInvariant();
            string? detail = n.Contains("transcode killer", StringComparison.Ordinal) ? "Its limits apply first. CleanStream won't count a transcode it stops as a failure."
                : n.Contains("intro skip", StringComparison.Ordinal) ? "A skip counts as a seek, not a stall."
                : n.Contains("playback reporting", StringComparison.Ordinal) ? "It records the same plays. Nothing clashes."
                : n.Contains("enhanced", StringComparison.Ordinal) || n.Contains("javascript injector", StringComparison.Ordinal) || n.Contains("file transformation", StringComparison.Ordinal)
                    ? "It changes the web client. CleanStream doesn't change the web client, so nothing clashes."
                : null;
            if (detail is not null)
            {
                yield return new("cs-plugin-" + new string(n.Where(char.IsLetterOrDigit).ToArray()), CheckLevel.Info, name + " is installed", detail);
            }
        }
    }

    /// <summary>The checks as the API sends them: the worst first, in a stable order.</summary>
    public static JsonArray ToJson(IEnumerable<SetupCheck> checks)
    {
        var arr = new JsonArray();
        foreach (var c in checks.OrderByDescending(c => c.Level).ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            arr.Add(new JsonObject
            {
                ["id"] = c.Id,
                ["level"] = c.Level.ToString().ToLowerInvariant(),
                ["title"] = c.Title,
                ["detail"] = c.Detail,
            });
        }

        return arr;
    }
}
