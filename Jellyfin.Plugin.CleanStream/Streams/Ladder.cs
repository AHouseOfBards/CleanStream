using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Configuration;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>One quality step added under the original.</summary>
public sealed record Rung(int Bps, int Width, int Height, string PlaySessionId);

/// <summary>The rewritten master playlist and what was added.</summary>
public sealed record LadderPlan(string Playlist, IReadOnlyList<Rung> Rungs, int MainBandwidth, string Codec);

/// <summary>
/// Quality steps under the original in Jellyfin's master playlist, so the player can step down when the connection
/// can't keep up and back up when it can.
/// </summary>
/// <remarks>
/// Jellyfin's own adaptive variants are 200 kbps apart and never offered for copied video
/// (DynamicHlsHelper.EnableAdaptiveBitrateStreaming, 12.0–12.4), so they don't help a 38 Mbps remux on a 20 Mbps link.
/// Each step is a Jellyfin transcode under its own play session id, because Jellyfin names a stream's files after the
/// play session (StreamingHelpers.GetOutputFilePath): steps sharing one would mix two encodes' segments.
/// hls.js only switches between variants with the same codec family and VIDEO-RANGE (findBestLevel in 1.6), so steps
/// copy the original's CODECS and VIDEO-RANGE. Jellyfin transcodes HDR only to 8-bit SDR ("We only transcode to HEVC
/// 8-bit for now", EncodingHelper), so an HDR film's steps are tone-mapped SDR labelled PQ: the picture changes from
/// HDR to SDR when it steps down. Apple's players read VIDEO-RANGE strictly, so steps go only to hls.js and ExoPlayer
/// (<see cref="ClientFits"/>). Jellyfin drops MaxHeight unless MaxWidth is set too (ResolutionNormalizer), so steps set
/// both.
/// </remarks>
public static class Ladder
{
    /// <summary>The step bitrates in Mbps (design 5a), highest first.</summary>
    public static readonly double[] RungMbps = { 40, 25, 16, 10, 6.5, 4, 2.5 };

    /// <summary>Segment length for the original and its steps. Jellyfin uses 6 s for copied video: 28 MB at 38 Mbps.</summary>
    public const int SegmentSeconds = 3;

    // A step within this share of the original's bitrate isn't worth a separate encode.
    private const double MaxShareOfOriginal = 0.8;

    private static readonly Regex RungId = new(@"^(.+)-cs(\d{3,6})$", RegexOptions.Compiled);
    private static readonly Regex Bandwidth = new(@"(?<=[:,])BANDWIDTH=(\d+)", RegexOptions.Compiled);
    private static readonly Regex AverageBandwidth = new(@"(?<=[:,])AVERAGE-BANDWIDTH=\d+", RegexOptions.Compiled);
    private static readonly Regex Resolution = new(@"(?<=[:,])RESOLUTION=(\d+)x(\d+)", RegexOptions.Compiled);
    private static readonly Regex Codecs = new("(?<=[:,])CODECS=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex VideoRange = new(@"(?<=[:,])VIDEO-RANGE=([A-Z]+)", RegexOptions.Compiled);
    private static readonly Regex Supplemental = new(",SUPPLEMENTAL-CODECS=\"[^\"]*\"", RegexOptions.Compiled);

    // Players that read VIDEO-RANGE strictly or use the platform's own HLS player.
    private static readonly string[] NotHlsJs = { "iPhone", "iPad", "iPod", "CriOS", "FxiOS", "Web0S", "webOS", "Tizen", "SMART-TV", "AppleCoreMedia", "CFNetwork", "AppleTV" };

    public static StreamAction Decide(CleanStreamMode mode, bool managed, bool ladder)
    {
        if (mode == CleanStreamMode.Off || !managed || !ladder)
        {
            return StreamAction.Off;
        }

        return mode == CleanStreamMode.On ? StreamAction.Apply : StreamAction.Watch;
    }

    /// <summary>
    /// Whether this player switches between the steps: hls.js (jellyfin-web in Chrome, Edge, Firefox and the Android
    /// app's WebView; htmlMediaHelper.enableHlsJsPlayer) or ExoPlayer (the Android TV app).
    /// </summary>
    public static bool ClientFits(string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent))
        {
            return false;
        }

        if (userAgent.Contains("AndroidXMedia3", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("ExoPlayer", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (NotHlsJs.Any(t => userAgent.Contains(t, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return userAgent.Contains("Chrome/", StringComparison.Ordinal) || userAgent.Contains("Firefox/", StringComparison.Ordinal);
    }

    /// <summary>Whether a play session id is a step's (base + "-cs" + kbps), and its base.</summary>
    public static bool IsRung(string? playSessionId, out string baseSession, out int kbps)
    {
        var m = RungId.Match(playSessionId ?? string.Empty);
        if (m.Success && int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out kbps))
        {
            baseSession = m.Groups[1].Value;
            return true;
        }

        baseSession = playSessionId ?? string.Empty;
        kbps = 0;
        return false;
    }

    /// <summary>Why this playlist gets no steps, or null when it does.</summary>
    public static string? WhyNot(string master, bool hevcEncoding, bool tonemapping)
    {
        Analyze(master, hevcEncoding, tonemapping, out var why);
        return why;
    }

    public static LadderPlan? Plan(string master, bool hevcEncoding, bool tonemapping)
        => Analyze(master, hevcEncoding, tonemapping, out _);

    private static LadderPlan? Analyze(string master, bool hevcEncoding, bool tonemapping, out string? why)
    {
        why = null;
        if (master is null || !master.StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            why = "not a playlist";
            return null;
        }

        var lines = master.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var main = -1;
        var variants = 0;
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                continue;
            }

            variants++;
            var codec = FirstCodec(lines[i]);
            if (lines[i + 1].Contains("AllowVideoStreamCopy=false", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("dvh", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("dav1", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            main = i;
            break;
        }

        if (main < 0)
        {
            why = variants == 0 ? "no variants" : "only transcoded variants";
            return null;
        }

        var inf = lines[main];
        var url = lines[main + 1];
        var first = FirstCodec(inf);
        var family = first.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) || first.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) ? "hevc"
            : first.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) || first.StartsWith("avc3", StringComparison.OrdinalIgnoreCase) ? "h264"
            : null;
        if (family is null)
        {
            why = "no steps for " + (first.Length == 0 ? "unknown" : first) + " video";
            return null;
        }

        if (family == "hevc" && !hevcEncoding)
        {
            why = "HEVC encoding is off on this server";
            return null;
        }

        var range = VideoRange.Match(inf) is { Success: true } r ? r.Groups[1].Value : "SDR";
        if (range != "SDR" && !tonemapping)
        {
            why = "tone mapping is off, so HDR steps would look washed out";
            return null;
        }

        var psid = Param(url, "PlaySessionId");
        if (string.IsNullOrEmpty(psid))
        {
            why = "no play session";
            return null;
        }

        if (IsRung(psid, out _, out _))
        {
            why = "already has steps";
            return null;
        }

        if (!Bandwidth.Match(inf).Success || !int.TryParse(Bandwidth.Match(inf).Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mainBps))
        {
            why = "no bandwidth on the original";
            return null;
        }

        int? srcW = null, srcH = null;
        if (Resolution.Match(inf) is { Success: true } res)
        {
            srcW = int.Parse(res.Groups[1].Value, CultureInfo.InvariantCulture);
            srcH = int.Parse(res.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        var audioBps = int.TryParse(Param(url, "AudioBitrate"), NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? Math.Clamp(a, 64_000, 320_000) : 192_000;
        var segment = Param(url, "SegmentLength");
        var mainUrl = segment is null ? SetParams(url, ("SegmentLength", SegmentSeconds.ToString(CultureInfo.InvariantCulture))) : url;
        segment ??= SegmentSeconds.ToString(CultureInfo.InvariantCulture);

        var rungs = new List<Rung>();
        var added = new List<string>();
        foreach (var mbps in RungMbps)
        {
            var bps = (int)Math.Round(mbps * 1_000_000);
            if (bps > MaxShareOfOriginal * mainBps)
            {
                continue;
            }

            var cap = mbps >= 25 ? 3840 : mbps >= 10 ? 1920 : mbps >= 4 ? 1280 : 854;
            var w = srcW is { } sw ? Math.Min(sw, cap) : cap;
            int? h = srcW is { } sw2 && srcH is { } sh ? 2 * (int)Math.Round(sh * (double)w / sw2 / 2, MidpointRounding.AwayFromZero) : null;
            var id = psid + "-cs" + (bps / 1000).ToString(CultureInfo.InvariantCulture);

            var line = Bandwidth.Replace(inf, "BANDWIDTH=" + bps.ToString(CultureInfo.InvariantCulture));
            line = AverageBandwidth.Replace(line, "AVERAGE-BANDWIDTH=" + bps.ToString(CultureInfo.InvariantCulture));
            if (h is not null)
            {
                line = Resolution.Replace(line, $"RESOLUTION={w}x{h}");
            }

            line = Supplemental.Replace(line, string.Empty);

            var stepParams = new List<(string, string)>
            {
                ("VideoCodec", family),
                ("VideoBitrate", (bps - audioBps).ToString(CultureInfo.InvariantCulture)),
                ("MaxWidth", w.ToString(CultureInfo.InvariantCulture)),
                ("AllowVideoStreamCopy", "false"),
                ("PlaySessionId", id),
                ("SegmentLength", segment),
            };
            if (h is not null)
            {
                stepParams.Insert(3, ("MaxHeight", h.Value.ToString(CultureInfo.InvariantCulture)));
            }

            added.Add(line);
            added.Add(SetParams(url, stepParams.ToArray()));
            rungs.Add(new Rung(bps, w, h ?? 0, id));
        }

        // An HDR original's steps again, labelled SDR. On an SDR screen hls.js picks Jellyfin's SDR set over the PQ one
        // (videoPreference) and would find no steps there. The pictures are SDR either way; the URLs are the same encode.
        if (range != "SDR")
        {
            var sdr = added.Select((l, i) => i % 2 == 0 ? VideoRange.Replace(l, "VIDEO-RANGE=SDR") : l).ToList();
            added.AddRange(sdr);
        }

        var output = new List<string>(lines.Length + added.Count);
        output.AddRange(lines.Take(main + 1));
        output.Add(mainUrl);
        output.AddRange(added);
        output.AddRange(lines.Skip(main + 2));
        return new LadderPlan(string.Join('\n', output), rungs, mainBps, family);
    }

    private static string FirstCodec(string inf)
        => Codecs.Match(inf) is { Success: true } m ? m.Groups[1].Value.Split(',')[0].Trim() : string.Empty;

    private static string? Param(string url, string key)
    {
        var q = url.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
        {
            return null;
        }

        foreach (var part in url[(q + 1)..].Split('&'))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            var k = eq < 0 ? part : part[..eq];
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return eq < 0 ? string.Empty : part[(eq + 1)..];
            }
        }

        return null;
    }

    // Sets query values without touching the rest of the URL (Jellyfin's lists keep their raw commas).
    private static string SetParams(string url, params (string Key, string Value)[] values)
    {
        var q = url.IndexOf('?', StringComparison.Ordinal);
        var path = q < 0 ? url : url[..q];
        var parts = q < 0 || q == url.Length - 1 ? new List<string>() : url[(q + 1)..].Split('&').ToList();
        foreach (var (key, value) in values)
        {
            var i = parts.FindIndex(p => string.Equals(p.Split('=', 2)[0], key, StringComparison.OrdinalIgnoreCase));
            var pair = key + "=" + value;
            if (i >= 0)
            {
                parts[i] = pair;
            }
            else
            {
                parts.Add(pair);
            }
        }

        return path + "?" + string.Join('&', parts);
    }
}
