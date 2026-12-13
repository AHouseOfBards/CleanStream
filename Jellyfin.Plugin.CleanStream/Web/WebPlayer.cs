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

    public static BufferAction Decide(CleanStreamMode mode, bool managed, bool webBuffer, bool tvApps, bool isTv)
    {
        if (mode == CleanStreamMode.Off || !managed || !webBuffer || (isTv && !tvApps))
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
            if (o[name] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d)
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

        if (Text(o, "hlsVersion") is { } ver && VersionText.IsMatch(ver))
        {
            r["hlsVersion"] = ver;
        }

        if (o["isTv"] is JsonValue tv && tv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            r["isTv"] = tv.GetValue<bool>();
        }

        return r;
    }

    private static string? Text(JsonObject o, string name)
        => o[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
