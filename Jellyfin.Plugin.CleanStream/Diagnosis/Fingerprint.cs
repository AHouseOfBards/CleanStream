using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Failure fingerprints (decision F2): what a stream is made of, so a failed start can be compared with what the
/// same app has played. The suspect is a detail the failure has and none of that app's successes do. 0.3 only
/// reports what it would try; nothing is changed.
/// </summary>
public static class Fingerprint
{
    /// <summary>Played this far (position moved this much) counts as a success.</summary>
    public const double SuccessSeconds = 60;

    /// <summary>The details of the version a session plays, and of the audio and subtitle tracks it uses.</summary>
    public static SortedDictionary<string, string> Of(PlaySession s)
    {
        var f = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var src = s.Source;
        if (src is null)
        {
            return f;
        }

        Add(f, "container", Ev.Str(src, "container"));
        var video = Ev.Obj(src, "video");
        foreach (var key in new[] { "codec", "profile", "level", "bitDepth", "codecTag", "range" })
        {
            Add(f, "video." + key, Text(video?[key]));
        }

        var audioIndex = Ev.RequestNum(s.PlaybackInfo, "audioStreamIndex") ?? Ev.Num(src, "defaultAudioIndex");
        var audio = Ev.Arr(src, "audio").FirstOrDefault(a => Ev.Num(a, "index") == audioIndex) ?? Ev.Arr(src, "audio").FirstOrDefault();
        Add(f, "audio.codec", Ev.Str(audio, "codec"));
        Add(f, "audio.channels", Text(audio?["channels"]));

        var subIndex = Ev.RequestNum(s.PlaybackInfo, "subtitleStreamIndex") ?? Ev.Num(src, "defaultSubtitleIndex");
        if (subIndex is >= 0 && Ev.Arr(src, "subtitles").FirstOrDefault(x => Ev.Num(x, "index") == subIndex) is { } sub)
        {
            Add(f, "subtitle.codec", Ev.Str(sub, "codec"));
        }

        return f;
    }

    /// <summary>Whether the app played this session: the position moved at least <see cref="SuccessSeconds"/>.</summary>
    public static bool Played(PlaySession s)
    {
        var positions = s.Reports.Select(r => Ev.Num(r, "positionTicks")).OfType<double>().ToList();
        return positions.Count >= 2 && (positions.Max() - positions.Min()) / 1e7 >= SuccessSeconds;
    }

    /// <summary>
    /// The failure's details that none of the app's successes had. With no successes to compare there's no
    /// evidence, so no suspects, rather than every detail.
    /// </summary>
    public static List<string> Suspects(SortedDictionary<string, string> failure, IReadOnlyList<SortedDictionary<string, string>> successes)
    {
        if (successes.Count == 0)
        {
            return new List<string>();
        }

        return failure.Where(p => !successes.Any(s => s.TryGetValue(p.Key, out var v) && string.Equals(v, p.Value, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Key + "=" + p.Value)
            .ToList();
    }

    /// <summary>
    /// The least change that could work, in decision F2's order: remux or retag (lossless), drop HDR metadata,
    /// convert only the audio or change the subtitle, and last, re-encode the video.
    /// </summary>
    public static string? SmallestFix(IReadOnlyCollection<string> suspects)
    {
        bool Has(string prefix) => suspects.Any(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        if (suspects.Count == 0)
        {
            return null;
        }

        if (suspects.Any(x => x.Equals("video.codecTag=hev1", StringComparison.OrdinalIgnoreCase)))
        {
            return "Retag the video to hvc1 (no re-encoding)";
        }

        if (Has("container=") || Has("video.codecTag="))
        {
            return "Remux into another container (no re-encoding)";
        }

        if (suspects.Any(x => x.StartsWith("video.range=", StringComparison.OrdinalIgnoreCase) && (x.Contains("DOVI", StringComparison.OrdinalIgnoreCase) || x.Contains("HDR10Plus", StringComparison.OrdinalIgnoreCase))))
        {
            return "Drop the Dolby Vision or HDR10+ metadata, keeping the video";
        }

        if (Has("audio."))
        {
            return "Convert only the audio";
        }

        if (Has("subtitle."))
        {
            return "Turn the subtitle off or use a text one";
        }

        return "Re-encode the video";
    }

    private static void Add(SortedDictionary<string, string> f, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            f[key] = value;
        }
    }

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<string>(out var s))
        {
            return s;
        }

        return Ev.Num(v) is { } d ? d.ToString(CultureInfo.InvariantCulture) : v.ToJsonString();
    }
}
