using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// One play session's events, put together: the PlaybackInfo request that opened it, the version it plays, the
/// app's reports and the server's deliveries. Built from the probe log; never throws on missing parts.
/// </summary>
public sealed class PlaySession
{
    private PlaySession(string id, List<JsonObject> events)
    {
        Id = id;
        All = events;
        Deliveries = events.Where(e => Ev.Str(e, "kind") == "delivery").ToList();
        Reports = events.Where(e => Ev.Str(e, "kind") is "start" or "progress" or "stop").ToList();
        PlaybackInfo = events.LastOrDefault(e => Ev.Str(e, "kind") == "playbackinfo" && Ev.Obj(e, "response") is not null);
        Sources = Ev.Arr(Ev.Obj(PlaybackInfo, "response"), "mediaSources").ToList();
        var lastReport = Reports.LastOrDefault();
        MediaSourceId = Ev.Str(lastReport, "mediaSourceId") is { Length: > 0 } m ? m
            : Deliveries.Select(d => Ev.Str(d, "mediaSourceId")).LastOrDefault(s => !string.IsNullOrEmpty(s));
        Source = Sources.FirstOrDefault(s => SameId(Ev.Str(s, "id"), MediaSourceId)) ?? (Sources.Count > 0 ? Sources[0] : null);
    }

    public string Id { get; }

    /// <summary>Every event, oldest first.</summary>
    public List<JsonObject> All { get; }

    public List<JsonObject> Deliveries { get; }

    public List<JsonObject> Reports { get; }

    public JsonObject? PlaybackInfo { get; }

    public List<JsonObject> Sources { get; }

    /// <summary>The version being played, as PlaybackInfo described it.</summary>
    public JsonObject? Source { get; }

    public string? MediaSourceId { get; }

    public DateTime First => Ev.Time(All[0]) ?? DateTime.MinValue;

    public DateTime Last => Ev.Time(All[^1]) ?? DateTime.MinValue;

    /// <summary>A field from the newest event that has it (reports first, then PlaybackInfo, then deliveries).</summary>
    public string? Field(string key)
        => Reports.Select(r => Ev.Str(r, key)).LastOrDefault(v => !string.IsNullOrEmpty(v))
           ?? Ev.Str(PlaybackInfo, key)
           ?? Deliveries.Select(r => Ev.Str(r, key)).LastOrDefault(v => !string.IsNullOrEmpty(v));

    public string? UserId => Field("userId");

    public string? ItemId => Field("itemId") ?? Ev.Str(Ev.Obj(PlaybackInfo, "request"), "itemId");

    public string? Client => Field("client") ?? Ev.Str(Ev.Obj(PlaybackInfo, "auth"), "Client");

    public string? Device => Field("device") ?? Ev.Str(Ev.Obj(PlaybackInfo, "auth"), "Device");

    public string? PlayMethod => Field("playMethod");

    /// <summary>The source file's path, from PlaybackInfo.</summary>
    public string? Path => Ev.Str(Source, "path");

    /// <summary>Whether the video is copied (direct play, direct stream, remux) rather than re-encoded.</summary>
    public bool VideoCopied
    {
        get
        {
            var t = Reports.Select(r => Ev.Obj(r, "transcode")).LastOrDefault(x => x is not null);
            if (t is not null && Ev.Bool(t, "videoDirect") is { } direct)
            {
                return direct;
            }

            return PlayMethod is "DirectPlay" or "DirectStream" or null;
        }
    }

    /// <summary>The segment length: from the playlist, else Jellyfin's defaults (6 s copied, 3 s transcoded).</summary>
    public double SegmentSeconds => Deliveries.Select(e => Ev.Num(e, "segmentSeconds")).LastOrDefault(s => s is > 0) ?? (VideoCopied ? 6 : 3);

    /// <summary>The transcode reasons: from the session's own reports, else from PlaybackInfo's answer.</summary>
    public string? TranscodeReasons
        => Reports.Select(r => Ev.Str(Ev.Obj(r, "transcode"), "reasons")).LastOrDefault(s => !string.IsNullOrEmpty(s) && s != "0")
           ?? (Ev.Str(Source, "transcodeReasons") is { } s && s != "0" ? s : null);

    /// <summary>Groups events by play session (the field, or PlaybackInfo's answer), oldest first in each.</summary>
    public static List<PlaySession> Group(IEnumerable<JsonObject> events)
    {
        var by = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (Ev.Str(e, "kind") is "delivery" or "start" or "progress" or "stop" or "playbackinfo" && ProbeLogFiles.SessionOf(e) is { } id)
            {
                if (!by.TryGetValue(id, out var list))
                {
                    by[id] = list = new List<JsonObject>();
                }

                list.Add(e);
            }
        }

        return by.Select(p => new PlaySession(p.Key, p.Value.OrderBy(e => Ev.Time(e) ?? DateTime.MinValue).ToList())).ToList();
    }

    /// <summary>Jellyfin writes ids with and without dashes, in either case.</summary>
    public static bool SameId(string? a, string? b)
        => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
           && (Guid.TryParse(a, out var ga) && Guid.TryParse(b, out var gb) ? ga == gb : string.Equals(a, b, StringComparison.OrdinalIgnoreCase));

    /// <summary>When a delivery's request started: it's logged when the response ends.</summary>
    public static DateTime? RequestStart(JsonObject delivery)
        => Ev.Time(delivery) is { } t ? t - TimeSpan.FromMilliseconds(Ev.Num(delivery, "totalMs") ?? 0) : null;
}
