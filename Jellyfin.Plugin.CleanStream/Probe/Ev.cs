using System.Globalization;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.CleanStream.Probe;

/// <summary>Reads fields from a probe event without throwing on a missing or odd value.</summary>
public static class Ev
{
    public static string? Str(JsonObject? e, string key) => e?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? Bool(JsonObject? e, string key) => e?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static double? Num(JsonObject? e, string key) => Num(e?[key]);

    /// <summary>
    /// A number however it's held: a parsed document holds a JsonElement, which answers as double, but a value built
    /// in code holds its own type, and a JsonValue of int won't answer as double.
    /// </summary>
    public static double? Num(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<double>(out var d))
        {
            return d;
        }

        if (v.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }

        return v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static JsonObject? Obj(JsonObject? e, string key) => e?[key] as JsonObject;

    public static IEnumerable<JsonObject> Arr(JsonObject? e, string key) => (e?[key] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    public static DateTime? Time(JsonObject? e) => e is null ? null : ProbeLog.ParseTime(e);

    /// <summary>A field from a key that may be camelCase (query arguments) or PascalCase (a posted body).</summary>
    public static JsonNode? AnyCase(JsonObject? e, string key)
    {
        if (e is null)
        {
            return null;
        }

        foreach (var (k, v) in e)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }

        return null;
    }

    /// <summary>A PlaybackInfo request value, from the query arguments or the posted body.</summary>
    public static double? RequestNum(JsonObject? playbackInfo, string key)
    {
        var req = Obj(playbackInfo, "request");
        return Num(AnyCase(req, key)) ?? Num(AnyCase(AnyCase(req, "playbackInfoDto") as JsonObject, key));
    }
}
