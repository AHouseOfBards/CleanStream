using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Configuration;

namespace Jellyfin.Plugin.CleanStream.Web;

/// <summary>What the injected script does with the web player's buffer.</summary>
public enum BufferAction
{
    /// <summary>Leave hls.js exactly as Jellyfin set it up.</summary>
    Off,

    /// <summary>Report what it would set, change nothing (Watch only).</summary>
    Watch,

    /// <summary>Set it.</summary>
    Apply
}

/// <summary>The rules behind the injected web script (cleanstream.js) and its reports.</summary>
public static class WebPlayer
{
    /// <summary>
    /// The buffer ceiling the script gives hls.js, in seconds. Jellyfin passes maxMaxBufferLength 6 at 25 Mbps and
    /// up on Chrome and Firefox (htmlVideoPlayer/plugin.js, setSrcWithHlsJs, 12.0–12.4), which is what freezes on a
    /// short dropout. hls.js still holds the buffer to maxBufferSize (60 MB), so a high bitrate gets fewer seconds,
    /// never more memory: that cap is what jellyfin-web#876's 6 s was protecting.
    /// </summary>
    public const int MaxBufferSec = 30;

    private static readonly Regex SessionId = new("^[A-Za-z0-9-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex Word = new("^[A-Za-z]{1,40}$", RegexOptions.Compiled);
    private static readonly Regex VersionText = new(@"^[0-9][0-9.]{0,15}$", RegexOptions.Compiled);

    // Field -> allowed range. Anything else in a report is dropped.
    private static readonly Dictionary<string, (double Min, double Max)> Numbers = new(StringComparer.Ordinal)
    {
        ["bufferAheadSec"] = (0, 3600),
        ["bandwidthBps"] = (0, 1e10),
        ["levelBitrate"] = (0, 1e10),
        ["maxBufferSec"] = (0, 3600),
        ["targetBufferSec"] = (0, 3600),
        ["waiting"] = (0, 100_000),
        ["errors"] = (0, 100_000),
        ["droppedFrames"] = (0, 10_000_000),
    };

    public static BufferAction Decide(CleanStreamMode mode, bool managed, bool webBuffer)
    {
        if (mode == CleanStreamMode.Off || !managed || !webBuffer)
        {
            return BufferAction.Off;
        }

        return mode == CleanStreamMode.On ? BufferAction.Apply : BufferAction.Watch;
    }

    /// <summary>
    /// A player report reduced to known fields with sane values, or null when it has no valid play session. Who sent
    /// it is added by the caller from the token; a body never says who it's from.
    /// </summary>
    public static JsonObject? Sanitize(JsonNode? body)
    {
        if (body is not JsonObject o || Text(o, "playSessionId") is not { } ps || !SessionId.IsMatch(ps))
        {
            return null;
        }

        var r = new JsonObject { ["playSessionId"] = ps };
        foreach (var (name, (min, max)) in Numbers)
        {
            if (o[name] is JsonValue v && Number(v) is { } d
                && double.IsFinite(d) && d >= min && d <= max)
            {
                r[name] = Math.Round(d, 2);
            }
        }

        if (Text(o, "action") is "apply" or "watch" or "off")
        {
            r["action"] = Text(o, "action");
        }

        if (Text(o, "fatalError") is { } fatal && Word.IsMatch(fatal))
        {
            r["fatalError"] = fatal;
        }

        // Which errors, as hls.js names them (bufferFullError, fragLoadError...), counted: at most 10 kinds.
        if (o["errorDetails"] is JsonObject kinds)
        {
            var kept = new JsonObject();
            foreach (var (name, value) in kinds)
            {
                if (kept.Count >= 10)
                {
                    break;
                }

                if (Word.IsMatch(name) && value is JsonValue v && Number(v) is { } n
                    && double.IsFinite(n) && n >= 0 && n <= 100_000)
                {
                    kept[name] = Math.Round(n);
                }
            }

            if (kept.Count > 0)
            {
                r["errorDetails"] = kept;
            }
        }

        if (Text(o, "hlsVersion") is { } ver && VersionText.IsMatch(ver))
        {
            r["hlsVersion"] = ver;
        }

        return r;
    }

    // A JSON number, whether it was parsed (a JsonElement) or built in code: TryGetValue<double> refuses a boxed int.
    private static double? Number(JsonValue v)
        => v.GetValueKind() == JsonValueKind.Number
           && double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            ? d : null;

    private static string? Text(JsonObject o, string name)
        => o[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
