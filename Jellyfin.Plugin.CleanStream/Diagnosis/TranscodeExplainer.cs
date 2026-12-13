using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// "Why is this transcoding?" (design 4.5): Jellyfin's transcode reasons in plain words, each with what would avoid
/// it. Where the file holds the answer (a text subtitle next to the PGS one, an AC-3 track next to TrueHD, an SDR
/// version next to the HDR one) the fix names it.
/// </summary>
public static class TranscodeExplainer
{
    private static readonly HashSet<string> PictureSubtitles = new(StringComparer.OrdinalIgnoreCase) { "pgs", "pgssub", "hdmv_pgs_subtitle", "dvdsub", "dvd_subtitle", "vobsub", "dvbsub", "dvb_subtitle" };
    private static readonly HashSet<string> CommonAudio = new(StringComparer.OrdinalIgnoreCase) { "aac", "ac3", "eac3", "mp3", "opus" };

    /// <summary>Every reason this class explains. A test matches it against Jellyfin's TranscodeReason, member by member.</summary>
    public static IReadOnlyCollection<string> Known => Texts.Keys;

    private static readonly Dictionary<string, Func<Context, (string Why, string Fix)>> Texts = new(StringComparer.Ordinal)
    {
        ["ContainerNotSupported"] = c => ($"The app can't open the {c.Container} container.", "Jellyfin repackages it into one the app opens, without re-encoding (a remux). Nothing is lost."),
        ["VideoCodecNotSupported"] = c => ($"The app can't play {c.VideoCodec} video.", c.OtherVersion(v => !Same(Ev.Str(v, "codec"), c.VideoCodec)) is { } o
            ? $"The \"{o}\" version uses another codec and may play directly."
            : "Only a version in a codec the app plays (usually H.264) avoids it."),
        ["AudioCodecNotSupported"] = c => ($"The app can't play {c.AudioCodec} audio. Only the audio is converted; the video is copied.", c.AudioAlternative() is { } alt
            ? $"The {alt} track would play directly: pick it in the player."
            : "A track in AAC, AC-3 or E-AC-3 would play directly."),
        ["SubtitleCodecNotSupported"] = c => c.SubtitleIsPicture
            ? ($"{Upper(c.SubtitleCodec)} subtitles are pictures, so they're burned into the video, and the whole video is re-encoded.", c.TextSubtitle() is { } t
                ? $"The {t} subtitle track is text and wouldn't need it: pick it in the player."
                : "Turn subtitles off, or add a text (SRT) subtitle file next to the video.")
            : ($"The app can't draw {Upper(c.SubtitleCodec)} subtitles, so they're burned into the video.", "An SRT version of the subtitles would avoid it."),
        ["AudioIsExternal"] = _ => ("The audio track is a separate file, so it's mixed in on the fly.", "Merge the track into the video file."),
        ["SecondaryAudioNotSupported"] = _ => ("The app only plays a file's first audio track, and another one was picked.", "Pick the first track, or make the language you want the file's first track."),
        ["StreamCountExceedsLimit"] = _ => ("The file has more tracks than the app accepts.", "Remove tracks nobody uses from the file."),
        ["VideoProfileNotSupported"] = c => ($"The app doesn't support the video's {c.Video("profile") ?? "profile"} profile.", c.OtherVersion(_ => true) is { } o ? $"The \"{o}\" version may play directly." : "Only a re-encoded version avoids it."),
        ["VideoRangeTypeNotSupported"] = c => ($"The app can't show {c.Video("range") ?? "this"} video, so it's converted to SDR (tone mapping).", c.OtherVersion(v => (Ev.Str(Ev.Obj(v, "video"), "range") ?? Ev.Str(v, "range")) is "SDR") is { } o
            ? $"The \"{o}\" version is SDR and would play directly."
            : (c.Video("range") ?? string.Empty).StartsWith("DOVIWithHDR10", StringComparison.Ordinal)
                ? "The file has an HDR10 layer under the Dolby Vision one. Dropping the Dolby Vision layer would keep HDR without re-encoding."
                : "An SDR version would play directly."),
        ["VideoCodecTagNotSupported"] = c => ($"The app refuses the video's \"{c.Video("codecTag")}\" tag.", string.Equals(c.Video("codecTag"), "hev1", StringComparison.OrdinalIgnoreCase)
            ? "Retagging the file to hvc1 fixes it without re-encoding."
            : "Remuxing the file with a standard tag fixes it without re-encoding."),
        ["VideoLevelNotSupported"] = c => ($"The video's level ({c.Video("level")}) is above what the app's decoder handles.", c.SmallerVersion() is { } o ? $"The \"{o}\" version may play directly." : "A lower-resolution version would play directly."),
        ["VideoResolutionNotSupported"] = c => ($"The video ({c.Video("width")}×{c.Video("height")}) is bigger than the app allows.", c.SmallerVersion() is { } o ? $"The \"{o}\" version is smaller and would play directly." : "A lower-resolution version would play directly."),
        ["VideoBitDepthNotSupported"] = c => ($"The app can't decode {c.Video("bitDepth")}-bit video.", c.OtherVersion(v => Ev.Num(Ev.Obj(v, "video"), "bitDepth") is 8) is { } o ? $"The \"{o}\" version is 8-bit and would play directly." : "An 8-bit version would play directly."),
        ["VideoFramerateNotSupported"] = c => ($"The frame rate ({c.Video("fps")}) is above the app's limit.", "A version at a lower frame rate would play directly."),
        ["VideoRotationNotSupported"] = _ => ("The video is rotated and the app can't turn it.", "Rotate the file itself."),
        ["RefFramesNotSupported"] = _ => ("The video uses more reference frames than the app's decoder allows.", "Only a re-encoded version avoids it."),
        ["AnamorphicVideoNotSupported"] = _ => ("The video has non-square pixels and the app can't stretch it.", "Only a re-encoded version avoids it."),
        ["InterlacedVideoNotSupported"] = _ => ("The video is interlaced and the app needs it de-interlaced.", "Only a de-interlaced version avoids it."),
        ["AudioChannelsNotSupported"] = c => ($"The app can't play {c.AudioChannels}-channel audio. Only the audio is converted.", c.AudioAlternative() is { } alt ? $"The {alt} track would play directly." : "A stereo or 5.1 track would play directly."),
        ["AudioProfileNotSupported"] = _ => ("The app doesn't support the audio's profile. Only the audio is converted.", "A track in AAC, AC-3 or E-AC-3 would play directly."),
        ["AudioSampleRateNotSupported"] = _ => ("The audio's sample rate is above the app's limit. Only the audio is converted.", "A track at 48 kHz would play directly."),
        ["AudioBitDepthNotSupported"] = _ => ("The audio's bit depth is above the app's limit. Only the audio is converted.", "A 16- or 24-bit track would play directly."),
        ["ContainerBitrateExceedsLimit"] = c => (c.MaxMbps is { } max && c.FileMbps is { } file
                ? $"The file needs {file} Mbps and the app's quality setting allows {max} Mbps."
                : "The file's bitrate is above the app's quality setting.",
            "If the connection is fast enough, raise the app's quality setting. On Auto, the app's own guess may be too low." + (c.SmallerVersion() is { } o ? $" The \"{o}\" version is smaller." : string.Empty)),
        ["VideoBitrateNotSupported"] = c => ("The video's bitrate is above the app's limit.", c.SmallerVersion() is { } o ? $"The \"{o}\" version may play directly." : "A smaller version would play directly."),
        ["AudioBitrateNotSupported"] = _ => ("The audio's bitrate is above the app's limit. Only the audio is converted.", "A lighter audio track would play directly."),
        ["UnknownVideoStreamInfo"] = _ => ("Jellyfin has no details of the video stream: the scan failed or never ran.", "Refresh the item's metadata. If that keeps failing, the file or its drive may be at fault (see Incidents)."),
        ["UnknownAudioStreamInfo"] = _ => ("Jellyfin has no details of the audio stream: the scan failed or never ran.", "Refresh the item's metadata. If that keeps failing, the file or its drive may be at fault (see Incidents)."),
        ["DirectPlayError"] = _ => ("Direct play failed in the app, so it asked again for a stream it can play.", "Failures shows what the app tripped on."),
    };

    /// <summary>
    /// Explains a flags string as Jellyfin writes it ("ContainerNotSupported, AudioCodecNotSupported"). An empty
    /// string or "0" gives an empty list. A reason this version doesn't know is still listed, with no fix.
    /// </summary>
    public static JsonArray Explain(string? reasons, JsonObject? source, IReadOnlyList<JsonObject>? allSources, JsonObject? playbackInfo)
    {
        var list = new JsonArray();
        if (string.IsNullOrWhiteSpace(reasons) || reasons.Trim() == "0")
        {
            return list;
        }

        var c = new Context(source, allSources ?? Array.Empty<JsonObject>(), playbackInfo);
        foreach (var r in reasons.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string why, fix;
            try
            {
                (why, fix) = Texts.TryGetValue(r, out var f) ? f(c) : ($"Jellyfin gave the reason \"{r}\".", string.Empty);
            }
            catch (Exception)
            {
                (why, fix) = ($"Jellyfin gave the reason \"{r}\".", string.Empty);
            }

            list.Add(new JsonObject { ["reason"] = r, ["why"] = why, ["fix"] = fix });
        }

        return list;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Upper(string? s) => string.IsNullOrEmpty(s) ? "These" : s.ToUpperInvariant();

    private sealed class Context
    {
        private readonly JsonObject? _source;
        private readonly IReadOnlyList<JsonObject> _all;

        public Context(JsonObject? source, IReadOnlyList<JsonObject> all, JsonObject? playbackInfo)
        {
            _source = source;
            _all = all;
            var audioIndex = Ev.RequestNum(playbackInfo, "audioStreamIndex") ?? Ev.Num(source, "defaultAudioIndex");
            var subtitleIndex = Ev.RequestNum(playbackInfo, "subtitleStreamIndex") ?? Ev.Num(source, "defaultSubtitleIndex");
            Audio = Ev.Arr(source, "audio").FirstOrDefault(a => Ev.Num(a, "index") == audioIndex) ?? Ev.Arr(source, "audio").FirstOrDefault();
            Subtitle = Ev.Arr(source, "subtitles").FirstOrDefault(s => Ev.Num(s, "index") == subtitleIndex);
            MaxMbps = Ev.RequestNum(playbackInfo, "maxStreamingBitrate") is { } m and > 0 ? Math.Round(m / 1e6, 1) : null;
            FileMbps = Ev.Num(source, "bitrate") is { } b and > 0 ? Math.Round(b / 1e6, 1) : null;
        }

        public JsonObject? Audio { get; }

        public JsonObject? Subtitle { get; }

        public double? MaxMbps { get; }

        public double? FileMbps { get; }

        public string Container => Ev.Str(_source, "container") ?? "file's";

        public string VideoCodec => Video("codec") ?? "this";

        public string AudioCodec => Ev.Str(Audio, "codec")?.ToUpperInvariant() ?? "this";

        public string AudioChannels => Ev.Num(Audio, "channels")?.ToString(CultureInfo.InvariantCulture) ?? "this many";

        public string? SubtitleCodec => Ev.Str(Subtitle, "codec");

        public bool SubtitleIsPicture => Subtitle is not null ? Ev.Bool(Subtitle, "text") != true && PictureSubtitles.Contains(SubtitleCodec ?? string.Empty) : true;

        public string? Video(string key)
        {
            var node = Ev.Obj(_source, "video")?[key];
            return node is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : Convert.ToString(v.GetValue<object>(), CultureInfo.InvariantCulture)) : null;
        }

        // Another track in the same language that most apps play (AAC, AC-3, E-AC-3), not the one picked.
        public string? AudioAlternative()
        {
            var lang = Ev.Str(Audio, "language");
            var alt = Ev.Arr(_source, "audio").FirstOrDefault(a => !ReferenceEquals(a, Audio)
                && CommonAudio.Contains(Ev.Str(a, "codec") ?? string.Empty)
                && (lang is null || Same(Ev.Str(a, "language"), lang)));
            return alt is null ? null : Describe(Ev.Str(alt, "codec"), Ev.Str(alt, "language"), Ev.Num(alt, "channels"));
        }

        // A text subtitle in the same language as the picture one.
        public string? TextSubtitle()
        {
            var lang = Ev.Str(Subtitle, "language");
            var alt = Ev.Arr(_source, "subtitles").FirstOrDefault(s => Ev.Bool(s, "text") == true && (lang is null || Same(Ev.Str(s, "language"), lang)));
            return alt is null ? null : Describe(Ev.Str(alt, "codec"), Ev.Str(alt, "language"), null);
        }

        public string? OtherVersion(Func<JsonObject, bool> match)
            => _all.Where(v => !ReferenceEquals(v, _source) && Ev.Str(v, "id") != Ev.Str(_source, "id")).FirstOrDefault(match) is { } v ? Ev.Str(v, "name") : null;

        public string? SmallerVersion()
        {
            var h = Ev.Num(Ev.Obj(_source, "video"), "height") ?? double.MaxValue;
            var rate = Ev.Num(_source, "bitrate") ?? double.MaxValue;
            return OtherVersion(v => (Ev.Num(Ev.Obj(v, "video"), "height") ?? Ev.Num(v, "height") ?? double.MaxValue) < h || (Ev.Num(v, "bitrate") ?? double.MaxValue) < rate);
        }

        private static string Describe(string? codec, string? lang, double? channels)
        {
            var parts = new List<string> { (codec ?? "other").ToUpperInvariant() };
            if (channels is { } ch)
            {
                parts.Add(ch switch { 6 => "5.1", 8 => "7.1", 2 => "stereo", _ => ch + "-channel" });
            }

            if (!string.IsNullOrEmpty(lang))
            {
                parts.Add(lang);
            }

            return string.Join(' ', parts);
        }
    }
}
