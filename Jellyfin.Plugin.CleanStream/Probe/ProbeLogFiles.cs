using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.CleanStream.Probe;

/// <summary>
/// What the probe log keeps about a user, on disk: which users are in it, and removing one. Campground.Shared's
/// UserDataCleanup calls this when a Jellyfin user is deleted, and its start-up sweep catches a deletion CleanStream
/// missed. Every file write in the probe folder holds <see cref="FileLock"/>, so a rewrite never races the log writer.
/// </summary>
public static class ProbeLogFiles
{
    /// <summary>Held by every write to the probe folder: the log writer, redaction, retention and user removal.</summary>
    public static readonly object FileLock = new();

    /// <summary>
    /// Whether an event belongs to the user: by <c>userId</c>, or by name for lines from before the id was recorded
    /// (names compare ignoring case, as Jellyfin's do).
    /// </summary>
    public static bool MatchesUser(JsonObject e, Guid userId, string? userName)
    {
        if (Text(e, "userId") is { } id && Guid.TryParse(id, out var g))
        {
            return g == userId;
        }

        return !string.IsNullOrEmpty(userName) && string.Equals(Text(e, "user"), userName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The user's own line, or a line of one of the user's play sessions. Segment and PlaybackInfo lines from before
    /// 0.3 carry no user, only the session.
    /// </summary>
    public static bool BelongsTo(JsonObject e, Guid userId, string? userName, IReadOnlySet<string> sessions)
        => MatchesUser(e, userId, userName) || (SessionOf(e) is { } s && sessions.Contains(s));

    /// <summary>The play session an event belongs to: its own field, or the PlaybackInfo answer's.</summary>
    public static string? SessionOf(JsonObject e)
    {
        var s = Text(e, "playSessionId");
        if (string.IsNullOrEmpty(s) && e["response"] is JsonObject r)
        {
            s = Text(r, "playSessionId");
        }

        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>
    /// Removes the user's events from every log file in <paramref name="folder"/> and returns how many went. A file
    /// with none of them is left untouched. Lines that don't parse are kept: they can't be shown to belong to anyone.
    /// </summary>
    public static int RemoveUser(string folder, Guid userId, string? userName)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var removed = 0;
        lock (FileLock)
        {
            var files = Directory.GetFiles(folder, "*.jsonl");

            // First pass: the user's play sessions, from every day, since a session can cross midnight.
            var sessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
            {
                foreach (var line in File.ReadLines(f))
                {
                    if (Parse(line) is { } e && MatchesUser(e, userId, userName) && SessionOf(e) is { } s)
                    {
                        sessions.Add(s);
                    }
                }
            }

            foreach (var f in files)
            {
                var lines = File.ReadAllLines(f);
                var keep = lines.Where(l => !(Parse(l) is { } e && BelongsTo(e, userId, userName, sessions))).ToList();
                if (keep.Count == lines.Length)
                {
                    // Not rewritten: retention deletes by last-write time, and a rewrite would keep an old day alive.
                    continue;
                }

                removed += lines.Length - keep.Count;
                var lastWrite = File.GetLastWriteTimeUtc(f);
                File.WriteAllLines(f + ".tmp", keep);
                File.Move(f + ".tmp", f, true);
                File.SetLastWriteTimeUtc(f, lastWrite);
            }
        }

        return removed;
    }

    /// <summary>
    /// Replaces the addresses in log files written before they were hashed (0.1–0.2 kept them in clear). Only lines
    /// that change are re-serialised, a file with none is left untouched, and the last-write time is kept for
    /// retention. Returns how many lines changed.
    /// </summary>
    public static int ProtectAddresses(string folder, Func<System.Net.IPAddress, string> hash)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var changed = 0;
        lock (FileLock)
        {
            foreach (var f in Directory.GetFiles(folder, "*.jsonl"))
            {
                var lines = File.ReadAllLines(f);
                var fileChanged = 0;
                for (var i = 0; i < lines.Length; i++)
                {
                    if (Parse(lines[i]) is not { } e || !Addresses.Fields.Any(e.ContainsKey))
                    {
                        continue;
                    }

                    var before = Addresses.Fields.Select(k => Text(e, k)).ToArray();
                    Addresses.Protect(e, hash, keepReal: false);
                    if (!Addresses.Fields.Select(k => Text(e, k)).SequenceEqual(before))
                    {
                        lines[i] = e.ToJsonString();
                        fileChanged++;
                    }
                }

                if (fileChanged == 0)
                {
                    continue;
                }

                changed += fileChanged;
                var lastWrite = File.GetLastWriteTimeUtc(f);
                File.WriteAllLines(f + ".tmp", lines);
                File.Move(f + ".tmp", f, true);
                File.SetLastWriteTimeUtc(f, lastWrite);
            }
        }

        return changed;
    }

    /// <summary>Every user id the log files in <paramref name="folder"/> hold, once each.</summary>
    public static IReadOnlyCollection<Guid> UserIds(string folder)
    {
        var ids = new HashSet<Guid>();
        if (!Directory.Exists(folder))
        {
            return ids;
        }

        foreach (var f in Directory.GetFiles(folder, "*.jsonl"))
        {
            foreach (var line in File.ReadLines(f))
            {
                if (Parse(line) is { } e && Text(e, "userId") is { } id && Guid.TryParse(id, out var g))
                {
                    ids.Add(g);
                }
            }
        }

        return ids;
    }

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject e, string name) =>
        e[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
