using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>What CleanStream does to a stream Jellyfin is about to start.</summary>
public enum StreamAction
{
    /// <summary>Jellyfin's command, untouched, and nothing recorded.</summary>
    Off,

    /// <summary>Records what it would change (Watch only).</summary>
    Watch,

    /// <summary>Changes it.</summary>
    Apply
}

/// <summary>
/// The rules for starting a stream without Jellyfin's long look at the file.
/// </summary>
/// <remarks>
/// Jellyfin starts every transcode and remux with <c>-analyzeduration 200M -probesize 1G</c> (ConfigurationOptions.cs,
/// 12.0–12.4). FFmpeg stops looking once it knows every stream, or at the first limit. Picture subtitles (PGS) never
/// tell it their size until one is shown, so on a Blu-ray remux it reads to a limit: on a 48 Mbps file that is the
/// full 1 GB before the first frame, 35 s on the owner's server, 134 s over a slower link. With 5 s the same file gave
/// its first segment in 1.2 s (3 s: 1.0 s), with the HEVC video and TrueHD audio found correctly.
/// Jellyfin's comment says files break "due to default value is 0"; FFmpeg treats 0 as 5 s, so 5 s is used here, and
/// only where Jellyfin's library scan already found the streams.
/// </remarks>
public static class FastStart
{
    /// <summary>Seconds of the file FFmpeg reads before streaming: FFmpeg's own default.</summary>
    public const int ProbeSeconds = 5;

    // Containers that describe their streams in a header. MPEG-TS and others find streams as packets arrive, so a
    // short look can miss one.
    private static readonly string[] HeaderContainers = { "mkv", "matroska", "webm", "mp4", "m4v", "mov" };

    private static readonly Regex AnalyzeDuration = new(@"(?<=^|\s)-analyzeduration\s+(\S+)", RegexOptions.Compiled);
    private static readonly Regex FfmpegNumber = new(@"^(\d+(?:\.\d+)?)([KMG]i?)?$", RegexOptions.Compiled);

    public static StreamAction Decide(CleanStreamMode mode, bool managed, bool fastStart)
    {
        if (mode == CleanStreamMode.Off || !managed || !fastStart)
        {
            return StreamAction.Off;
        }

        return mode == CleanStreamMode.On ? StreamAction.Apply : StreamAction.Watch;
    }

    /// <summary>Why this stream must keep Jellyfin's long look, or null when the short one is safe.</summary>
    public static string? WhyNot(EncodingJobInfo state)
    {
        var source = state.MediaSource;
        if (source is null || source.Protocol != MediaProtocol.File)
        {
            return "not a local file";
        }

        if (source.IsInfiniteStream || !string.IsNullOrEmpty(source.LiveStreamId) || state.IsSegmentedLiveStream)
        {
            return "live";
        }

        if (source.AnalyzeDurationMs > 0)
        {
            return "the source sets its own probe time";
        }

        var containers = (source.Container ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!containers.Any(c => HeaderContainers.Contains(c, StringComparer.OrdinalIgnoreCase)))
        {
            return "container " + (string.IsNullOrEmpty(source.Container) ? "unknown" : source.Container);
        }

        if (state.VideoStream is null || string.IsNullOrEmpty(state.VideoStream.Codec))
        {
            return "no video details from the library scan";
        }

        if (state.AudioStream is not null && string.IsNullOrEmpty(state.AudioStream.Codec))
        {
            return "no audio details from the library scan";
        }

        // Burning picture subtitles into the video needs their size, which is exactly what the long look waits for.
        if (state.SubtitleStream is { } sub && !sub.IsTextSubtitleStream && state.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode)
        {
            return "picture subtitles burned in";
        }

        return null;
    }

    /// <summary>
    /// The command with its first <c>-analyzeduration</c> set to <paramref name="seconds"/>, and the old value in
    /// seconds; null when there is none, it can't be read, or it is already no longer.
    /// </summary>
    public static (string Args, double FromSec)? Rewrite(string args, int seconds)
    {
        var m = AnalyzeDuration.Match(args ?? string.Empty);
        if (!m.Success || ParseMicroseconds(m.Groups[1].Value) is not { } fromUs)
        {
            return null;
        }

        var toUs = seconds * 1_000_000L;
        if (fromUs <= toUs)
        {
            return null;
        }

        var value = m.Groups[1];
        var rewritten = string.Concat(args.AsSpan(0, value.Index), toUs.ToString(CultureInfo.InvariantCulture), args.AsSpan(value.Index + value.Length));
        return (rewritten, fromUs / 1_000_000.0);
    }

    // FFmpeg's integer option forms: plain, or with an SI suffix (K, M, G) or a binary one (Ki, Mi, Gi).
    private static double? ParseMicroseconds(string text)
    {
        var m = FfmpegNumber.Match(text);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            return null;
        }

        var unit = m.Groups[2].Value;
        var scale = unit switch
        {
            "" => 1d,
            "K" => 1e3,
            "M" => 1e6,
            "G" => 1e9,
            "Ki" => 1024d,
            "Mi" => 1024d * 1024,
            _ => 1024d * 1024 * 1024,
        };
        return n * scale;
    }
}
