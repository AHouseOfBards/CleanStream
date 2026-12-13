using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Campground.Shared.Privacy;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Reads Jellyfin's own log around an incident (technical design 5b: "server log errors within ±30 s"), and finds the
/// FFmpeg log of the session's encode. Formats checked against Jellyfin 12.0 and 12.4: the file sink writes
/// <c>log_yyyyMMdd.log</c> with "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}] [{Level:u3}] [{ThreadId}] {SourceContext}:
/// {Message}" (Resources/Configuration/logging.json), and TranscodeManager names FFmpeg logs
/// "FFmpeg.{Transcode|Remux|DirectStream}-{yyyy-MM-dd_HH-mm-ss}_{MediaSourceId}_{8 hex}.log".
/// </summary>
public static class ServerLogs
{
    /// <summary>How much of the end of each log file is read: an incident is recent, and files reach 100 MB.</summary>
    public const int TailBytes = 4 * 1024 * 1024;

    private static readonly Regex Line = new(
        @"^\[(?<t>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2})\] \[(?<level>ERR|FTL|WRN)\] \[\d+\] (?<msg>.*)$",
        RegexOptions.Compiled);

    /// <summary>
    /// Warnings and errors within <paramref name="window"/> of the moment, oldest first, at most
    /// <paramref name="max"/>. Redacted, addresses masked. Never throws.
    /// </summary>
    public static JsonArray ErrorsNear(string? logDirectory, DateTime atUtc, TimeSpan window, int max = 20)
    {
        var result = new JsonArray();
        try
        {
            if (string.IsNullOrEmpty(logDirectory) || !Directory.Exists(logDirectory))
            {
                return result;
            }

            var from = atUtc - window;
            var to = atUtc + window;
            var files = new DirectoryInfo(logDirectory).GetFiles("log_*.log")
                .Where(f => f.LastWriteTimeUtc >= from)
                .OrderBy(f => f.Name, StringComparer.Ordinal);
            foreach (var f in files)
            {
                foreach (var raw in Tail(f.FullName))
                {
                    var m = Line.Match(raw);
                    if (!m.Success || !DateTimeOffset.TryParseExact(m.Groups["t"].Value, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                    {
                        continue;
                    }

                    var utc = t.UtcDateTime;
                    if (utc < from || utc > to)
                    {
                        continue;
                    }

                    var msg = m.Groups["msg"].Value;
                    result.Add(new JsonObject
                    {
                        ["t"] = utc.ToString("O"),
                        ["level"] = m.Groups["level"].Value,
                        ["message"] = Redactor.Redact(msg.Length > 400 ? msg[..400] + "…" : msg),
                    });
                    if (result.Count >= max)
                    {
                        return result;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Diagnosis is a bonus; a locked or odd log file mustn't stop the incident being kept.
        }

        return result;
    }

    /// <summary>The name of the newest FFmpeg log for the media source written around the moment, or null.</summary>
    public static string? FfmpegLogFor(string? logDirectory, string? mediaSourceId, DateTime atUtc)
    {
        try
        {
            if (string.IsNullOrEmpty(logDirectory) || string.IsNullOrEmpty(mediaSourceId) || !Directory.Exists(logDirectory))
            {
                return null;
            }

            // The id in the name is the request's own text, so try both forms.
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mediaSourceId };
            if (Guid.TryParse(mediaSourceId, out var g))
            {
                ids.Add(g.ToString("N"));
                ids.Add(g.ToString("D"));
            }

            return new DirectoryInfo(logDirectory).GetFiles("FFmpeg.*.log")
                .Where(f => ids.Any(id => f.Name.Contains("_" + id + "_", StringComparison.OrdinalIgnoreCase)))
                .Where(f => f.LastWriteTimeUtc >= atUtc.AddMinutes(-2) && f.CreationTimeUtc <= atUtc.AddSeconds(30))
                .OrderByDescending(f => f.CreationTimeUtc)
                .Select(f => f.Name)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IEnumerable<string> Tail(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = fs.Length > TailBytes;
        if (cut)
        {
            fs.Seek(-TailBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(fs, Encoding.UTF8);
        if (cut)
        {
            reader.ReadLine(); // the first line is usually cut part-way
        }

        var lines = new List<string>();
        while (reader.ReadLine() is { } l)
        {
            lines.Add(l);
        }

        return lines;
    }
}
