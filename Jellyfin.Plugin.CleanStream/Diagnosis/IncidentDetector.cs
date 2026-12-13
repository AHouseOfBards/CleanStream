using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Incident capture (technical design 5b): finds stalls, failed starts, restarts, errors and slow reads in the probe
/// events, and names the likely cause. Pure: the same events give the same incidents with the same ids, so running
/// it again over a window it has seen finds nothing new.
/// </summary>
public static class IncidentDetector
{
    /// <summary>A stall: the position didn't move for this long while the app said it was playing.</summary>
    public const double StallSeconds = 5;

    /// <summary>The same title started again within this long counts as a restart.</summary>
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(2);

    /// <summary>A stop this soon after the start, near the beginning, is a failed start.</summary>
    public const double FailedStartSeconds = 30;

    /// <summary>A request whose first byte took more than this many segment lengths is a slow read.</summary>
    public const double SlowFactor = 2;

    public static class Triggers
    {
        public const string Stall = "stall";
        public const string Error = "error";
        public const string SlowRead = "slow-read";
        public const string Restart = "restart";
        public const string FailedStart = "failed-start";
        public const string NoMediaInfo = "no-media-info";
    }

    public static class Causes
    {
        public const string Storage = "storage";
        public const string Transcoder = "transcoder";
        public const string RequestError = "request-error";
        public const string Network = "network";
        public const string MediaInfo = "missing-media-info";
        public const string App = "app";
        public const string Unknown = "unknown";
    }

    /// <summary>
    /// Every incident in the sessions whose moment is at least <paramref name="settle"/> old, so what follows it (a
    /// stop, a restart, the server log around it) has happened.
    /// </summary>
    public static List<JsonObject> Find(IReadOnlyList<PlaySession> sessions, DateTime nowUtc, TimeSpan settle)
    {
        var found = new List<JsonObject>();
        foreach (var s in sessions)
        {
            try
            {
                Stalls(s, found);
                Errors(s, found);
                SlowReads(s, found);
                FailedStart(s, sessions, found);
                NoMediaInfo(s, found);
            }
            catch (Exception)
            {
                // One odd session must not hide the others.
            }
        }

        Restarts(sessions, found);
        return found.Where(i => Ev.Time(i) is { } t && t <= nowUtc - settle).ToList();
    }

    private static void Stalls(PlaySession s, List<JsonObject> found)
    {
        var progress = s.Reports.Where(r => Ev.Str(r, "kind") == "progress").ToList();
        DateTime? from = null, to = null;
        double? at = null;
        for (var i = 1; i <= progress.Count; i++)
        {
            var stuck = i < progress.Count && Stuck(progress[i - 1], progress[i]);
            if (stuck)
            {
                from ??= Ev.Time(progress[i - 1]);
                to = Ev.Time(progress[i]);
                at ??= Ev.Num(progress[i], "positionTicks") / 1e7;
                continue;
            }

            if (from is { } f && to is { } t)
            {
                var stop = s.Reports.FirstOrDefault(r => Ev.Str(r, "kind") == "stop" && Ev.Time(r) is { } st && st >= t && (st - t).TotalSeconds <= 30);
                var gaveUp = stop is not null && Ev.Bool(stop, "playedToCompletion") != true;
                var seconds = Math.Round((t - f).TotalSeconds);
                var (cause, why) = StallCause(s, f);
                found.Add(Incident(s, Triggers.Stall, f.AddSeconds(StallSeconds), cause,
                    $"Playback froze for at least {seconds} s at {Clock(at)}." + (gaveUp ? " The viewer stopped soon after." : string.Empty) + why,
                    extra: new JsonObject { ["stalledSeconds"] = seconds, ["viewerStopped"] = gaveUp }));
            }

            from = to = null;
            at = null;
        }
    }

    private static bool Stuck(JsonObject a, JsonObject b)
    {
        if (Ev.Bool(a, "paused") == true || Ev.Bool(b, "paused") == true)
        {
            return false;
        }

        var dt = (Ev.Time(b) - Ev.Time(a))?.TotalSeconds ?? 0;
        return dt >= StallSeconds && Ev.Num(a, "positionTicks") is { } pa && Ev.Num(b, "positionTicks") is { } pb && Math.Abs(pb - pa) < 5e6;
    }

    // What the server was doing in the minute before the stall.
    private static (string Cause, string Why) StallCause(PlaySession s, DateTime stallStart)
    {
        var seg = s.SegmentSeconds;
        var near = s.Deliveries.Where(d => Ev.Time(d) is { } t && t <= stallStart.AddSeconds(StallSeconds) && t >= stallStart.AddSeconds(-60)).ToList();
        if (near.Any(d => Ev.Num(d, "status") >= 400))
        {
            return (Causes.RequestError, " Jellyfin answered a video request with an error just before.");
        }

        if (near.Where(d => Ev.Num(d, "segment") is >= 0).Select(d => Ev.Num(d, "firstByteMs")).Any(ms => ms > seg * 1000))
        {
            return s.VideoCopied
                ? (Causes.Storage, " Jellyfin was slow to read the file just before.")
                : (Causes.Transcoder, " Jellyfin was slow to encode the video just before.");
        }

        var segs = near.Where(d => Ev.Num(d, "segment") is >= 0).Select(d => Ev.Time(d)).OfType<DateTime>().OrderBy(t => t).ToList();
        var late = segs.Zip(segs.Skip(1), (a, b) => (b - a).TotalSeconds).Any(g => g > seg * SessionAnalyzer.LateFactor);
        if (late)
        {
            return (Causes.Network, " The server answered quickly but the app asked for video late: the connection couldn't keep up.");
        }

        return (Causes.Unknown, string.Empty);
    }

    private static void Errors(PlaySession s, List<JsonObject> found)
    {
        foreach (var group in Windows(s.Deliveries.Where(d => Ev.Num(d, "status") >= 400)))
        {
            var statuses = string.Join(", ", group.Select(d => Ev.Num(d, "status")!.Value.ToString(CultureInfo.InvariantCulture)).Distinct());
            var serverError = group.Any(d => Ev.Num(d, "status") >= 500);
            var cause = !serverError ? Causes.RequestError : s.VideoCopied ? Causes.Storage : Causes.Transcoder;
            found.Add(Incident(s, Triggers.Error, Ev.Time(group[0])!.Value, cause,
                $"Jellyfin answered {group.Count} video request{(group.Count == 1 ? string.Empty : "s")} with an error ({statuses}).",
                extra: new JsonObject { ["statuses"] = statuses }));
        }
    }

    private static void SlowReads(PlaySession s, List<JsonObject> found)
    {
        var limit = s.SegmentSeconds * SlowFactor * 1000;
        foreach (var group in Windows(s.Deliveries.Where(d => Ev.Num(d, "segment") is >= 0 && Ev.Num(d, "firstByteMs") > limit)))
        {
            var worst = group.Max(d => Ev.Num(d, "firstByteMs") ?? 0) / 1000;
            var cause = s.VideoCopied ? Causes.Storage : Causes.Transcoder;
            found.Add(Incident(s, Triggers.SlowRead, Ev.Time(group[0])!.Value, cause,
                $"Jellyfin took up to {worst:0.0} s to start sending a {s.SegmentSeconds:0.#} s piece of video" + (s.VideoCopied ? " (reading the file)." : " (encoding it)."),
                extra: new JsonObject { ["worstFirstByteMs"] = Math.Round(worst * 1000), ["slowRequests"] = group.Count }));
        }
    }

    private static void FailedStart(PlaySession s, IReadOnlyList<PlaySession> all, List<JsonObject> found)
    {
        var start = s.Reports.FirstOrDefault(r => Ev.Str(r, "kind") == "start");
        var stop = s.Reports.FirstOrDefault(r => Ev.Str(r, "kind") == "stop");
        var directPlayRetry = (s.TranscodeReasons ?? string.Empty).Contains("DirectPlayError", StringComparison.Ordinal);
        DateTime anchor;
        string summary;
        if (start is not null && stop is not null && Ev.Time(start) is { } t1 && Ev.Time(stop) is { } t2
            && (t2 - t1).TotalSeconds <= FailedStartSeconds && Ev.Bool(stop, "playedToCompletion") != true
            && (Ev.Num(stop, "positionTicks") ?? 0) / 1e7 < 5 && !Fingerprint.Played(s))
        {
            anchor = t2;
            summary = $"Playback stopped {Math.Round((t2 - t1).TotalSeconds)} s after it started, before the picture got going.";
        }
        else if (directPlayRetry && Ev.Time(s.PlaybackInfo) is { } pi)
        {
            anchor = pi;
            summary = "Direct play failed in the app, so it asked again for a stream.";
        }
        else
        {
            return;
        }

        var fingerprint = Fingerprint.Of(s);
        var successes = all.Where(o => !ReferenceEquals(o, s) && string.Equals(o.Client, s.Client, StringComparison.OrdinalIgnoreCase) && Fingerprint.Played(o))
            .Select(Fingerprint.Of).Where(f => f.Count > 0).ToList();
        var suspects = Fingerprint.Suspects(fingerprint, successes);
        var fp = new JsonObject();
        foreach (var (k, v) in fingerprint)
        {
            fp[k] = v;
        }

        found.Add(Incident(s, Triggers.FailedStart, anchor, Causes.App, summary, extra: new JsonObject
        {
            ["fingerprint"] = fp,
            ["comparedWith"] = successes.Count,
            ["suspects"] = new JsonArray(suspects.Select(x => (JsonNode?)x).ToArray()),
            ["wouldTry"] = Fingerprint.SmallestFix(suspects),
        }));
    }

    private static void NoMediaInfo(PlaySession s, List<JsonObject> found)
    {
        var response = Ev.Obj(s.PlaybackInfo, "response");
        if (response is null || Ev.Time(s.PlaybackInfo) is not { } t)
        {
            return;
        }

        var error = Ev.Str(response, "errorCode");
        var unknown = s.Sources.Any(src => (Ev.Str(src, "transcodeReasons") ?? string.Empty).Contains("Unknown", StringComparison.Ordinal)
                                           || (Ev.Obj(src, "video") is null && Ev.Str(src, "codec") is null && Ev.Num(src, "height") is null));
        if (string.IsNullOrEmpty(error) && !unknown)
        {
            return;
        }

        found.Add(Incident(s, Triggers.NoMediaInfo, t, Causes.MediaInfo,
            string.IsNullOrEmpty(error)
                ? "Jellyfin had no stream details for this file: its scan failed or never ran. A failing drive can cause this."
                : $"Jellyfin refused to play it ({error})."));
    }

    // The same user and title started again within two minutes of the previous try, which didn't finish.
    private static void Restarts(IReadOnlyList<PlaySession> sessions, List<JsonObject> found)
    {
        var groups = sessions.Where(s => s.ItemId is not null && s.Reports.Count > 0)
            .GroupBy(s => (s.UserId ?? s.Field("user") ?? string.Empty) + "|" + s.ItemId);
        foreach (var g in groups)
        {
            var list = g.OrderBy(s => s.First).ToList();
            for (var i = 1; i < list.Count; i++)
            {
                var prev = list[i - 1];
                var next = list[i];
                var gap = next.First - prev.Last;
                var finished = prev.Reports.Any(r => Ev.Bool(r, "playedToCompletion") == true);
                if (gap < TimeSpan.Zero || gap > RestartWindow || finished)
                {
                    continue;
                }

                // The previous try's own incident, if any, tells why; otherwise it's just a restart.
                var before = found.FirstOrDefault(x => Ev.Str(x, "playSessionId") == prev.Id);
                var cause = Ev.Str(before, "cause") ?? Causes.Unknown;
                found.Add(Incident(next, Triggers.Restart, next.First, cause,
                    $"The same title was started again {Math.Max(0, Math.Round(gap.TotalSeconds))} s after the last try stopped at {Clock(prev.Reports.Select(r => Ev.Num(r, "positionTicks")).LastOrDefault(p => p is not null) / 1e7)}.",
                    extra: new JsonObject { ["previousPlaySessionId"] = prev.Id }));
            }
        }
    }

    // Bursts within a minute are one incident.
    private static IEnumerable<List<JsonObject>> Windows(IEnumerable<JsonObject> events)
    {
        List<JsonObject>? current = null;
        DateTime start = default;
        foreach (var e in events.Where(e => Ev.Time(e) is not null).OrderBy(e => Ev.Time(e)))
        {
            var t = Ev.Time(e)!.Value;
            if (current is null || (t - start).TotalSeconds > 60)
            {
                if (current is not null)
                {
                    yield return current;
                }

                current = new List<JsonObject>();
                start = t;
            }

            current.Add(e);
        }

        if (current is not null)
        {
            yield return current;
        }
    }

    private static JsonObject Incident(PlaySession s, string trigger, DateTime at, string cause, string summary, JsonObject? extra = null)
    {
        var id = "inc-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trigger + "|" + s.Id + "|" + at.Ticks / TimeSpan.TicksPerSecond)), 0, 8).ToLowerInvariant();
        var requests = new JsonArray();
        foreach (var d in s.Deliveries.Where(d => Ev.Time(d) <= at.AddSeconds(10)).TakeLast(30))
        {
            requests.Add(new JsonObject
            {
                ["t"] = Ev.Str(d, "t"), ["segment"] = Ev.Num(d, "segment"), ["status"] = Ev.Num(d, "status"),
                ["firstByteMs"] = Ev.Num(d, "firstByteMs"), ["totalMs"] = Ev.Num(d, "totalMs"), ["bytes"] = Ev.Num(d, "bytes"),
            });
        }

        var progress = new JsonArray();
        foreach (var r in s.Reports.Where(r => Ev.Time(r) is { } t && t >= at.AddSeconds(-60) && t <= at.AddSeconds(30)))
        {
            progress.Add(new JsonObject
            {
                ["t"] = Ev.Str(r, "t"), ["kind"] = Ev.Str(r, "kind"),
                ["positionSec"] = Ev.Num(r, "positionTicks") is { } p ? Math.Round(p / 1e7, 1) : null, ["paused"] = Ev.Bool(r, "paused"),
            });
        }

        var o = new JsonObject
        {
            ["id"] = id,
            ["at"] = at.ToString("O"),
            ["trigger"] = trigger,
            ["cause"] = cause,
            ["summary"] = summary,
            ["playSessionId"] = s.Id,
            ["userId"] = s.UserId,
            ["user"] = s.Field("user"),
            ["client"] = s.Client,
            ["device"] = s.Device,
            ["item"] = s.Field("item"),
            ["itemId"] = s.ItemId,
            ["mediaSourceId"] = s.MediaSourceId,
            ["playMethod"] = s.PlayMethod,
            ["path"] = s.Path,
            ["drive"] = Drives.DriveOf(s.Path),
            ["requests"] = requests,
            ["progress"] = progress,
        };
        if (extra is not null)
        {
            foreach (var (k, v) in extra.ToList())
            {
                extra.Remove(k);
                o[k] = v;
            }
        }

        // "t" is the probe log's own time field; the detector keeps it equal to the moment, for sorting and retention.
        o["t"] = at.ToString("O");
        return o;
    }

    private static string Clock(double? seconds)
    {
        if (seconds is not { } s || s < 0)
        {
            return "an unknown point";
        }

        var t = TimeSpan.FromSeconds(Math.Round(s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}
