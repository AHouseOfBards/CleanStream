using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Which drive and library a file is on, and how each drive is doing (design 4.7: "counts per drive and library make
/// a failing disk obvious"). A drive is the volume part of the path: "E:", "\\server\share", or the first two
/// folders of a Unix path ("/mnt/disk1").
/// </summary>
public static class Drives
{
    public static string? DriveOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var p = path.Trim();
        if (p.Length >= 2 && char.IsLetter(p[0]) && p[1] == ':')
        {
            return char.ToUpperInvariant(p[0]) + ":";
        }

        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal))
        {
            var parts = p.Substring(2).Split('\\', '/');
            return parts.Length >= 2 ? @"\\" + parts[0] + @"\" + parts[1] : null;
        }

        var scheme = p.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            var parts = p.Substring(scheme + 3).Split('/');
            return parts.Length >= 2 ? p.Substring(0, scheme + 3) + parts[0] + "/" + parts[1] : null;
        }

        if (p.StartsWith('/'))
        {
            var parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => null,
                1 or 2 => "/" + parts[0],
                _ => "/" + parts[0] + "/" + parts[1],
            };
        }

        return null;
    }

    /// <summary>The library whose folder holds the path (the longest match), or null.</summary>
    public static string? LibraryOf(string? path, IReadOnlyList<(string Name, IReadOnlyList<string> Locations)> libraries)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var p = Normalise(path);
        string? best = null;
        var bestLength = -1;
        foreach (var (name, locations) in libraries)
        {
            foreach (var loc in locations)
            {
                var l = Normalise(loc).TrimEnd('/') + "/";
                if (p.StartsWith(l, StringComparison.OrdinalIgnoreCase) && l.Length > bestLength)
                {
                    best = name;
                    bestLength = l.Length;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// One line per drive: sessions, how fast it answered copied video (median and 95th percentile time to first
    /// byte, which is the disk when nothing is re-encoded), and incidents by cause.
    /// </summary>
    public static JsonArray Summary(IEnumerable<PlaySession> sessions, IEnumerable<JsonObject> incidents)
    {
        var rows = new Dictionary<string, (int Sessions, List<double> Ttfb, Dictionary<string, int> Causes, HashSet<string> Libraries)>(StringComparer.OrdinalIgnoreCase);

        (int Sessions, List<double> Ttfb, Dictionary<string, int> Causes, HashSet<string> Libraries) Row(string drive)
        {
            if (!rows.TryGetValue(drive, out var r))
            {
                rows[drive] = r = (0, new List<double>(), new Dictionary<string, int>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            }

            return r;
        }

        foreach (var s in sessions)
        {
            if (DriveOf(s.Path) is not { } drive)
            {
                continue;
            }

            var r = Row(drive);
            rows[drive] = (r.Sessions + 1, r.Ttfb, r.Causes, r.Libraries);
            if (s.VideoCopied)
            {
                r.Ttfb.AddRange(s.Deliveries.Where(d => Ev.Num(d, "segment") is >= 0 || Ev.Num(d, "status") is 206)
                    .Select(d => Ev.Num(d, "firstByteMs")).OfType<double>());
            }
        }

        foreach (var i in incidents)
        {
            if (Ev.Str(i, "drive") is not { } drive)
            {
                continue;
            }

            var r = Row(drive);
            var cause = Ev.Str(i, "cause") ?? "unknown";
            r.Causes[cause] = r.Causes.TryGetValue(cause, out var n) ? n + 1 : 1;
            if (Ev.Str(i, "library") is { } lib)
            {
                r.Libraries.Add(lib);
            }
        }

        var arr = new JsonArray();
        foreach (var (drive, r) in rows.OrderByDescending(x => x.Value.Causes.Values.Sum()).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var sorted = r.Ttfb.OrderBy(x => x).ToList();
            var causes = new JsonObject();
            foreach (var (c, n) in r.Causes.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                causes[c] = n;
            }

            arr.Add(new JsonObject
            {
                ["drive"] = drive,
                ["sessions"] = r.Sessions,
                ["copiedRequests"] = sorted.Count,
                ["firstByteMedianMs"] = sorted.Count == 0 ? null : Math.Round(sorted[sorted.Count / 2]),
                ["firstByteP95Ms"] = sorted.Count == 0 ? null : Math.Round(sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1)]),
                ["incidents"] = r.Causes.Values.Sum(),
                ["byCause"] = causes,
                ["libraries"] = new JsonArray(r.Libraries.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
            });
        }

        return arr;
    }

    private static string Normalise(string path) => path.Trim().Replace('\\', '/');
}
