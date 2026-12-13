using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Where the seconds went between pressing Play and the picture (0.3 "startup breakdown"). Each step is timed from
/// the PlaybackInfo request: the request itself, the playlist, the first video, and the app's "playing" report. The
/// server's share is the time Jellyfin took to answer (time to first byte), which a buffering proxy doesn't hide;
/// the rest is the app and the network.
/// </summary>
public static class StartupBreakdown
{
    public static JsonObject? Build(PlaySession s)
    {
        var pi = s.PlaybackInfo;
        var piEnd = Ev.Time(pi);
        var piMs = Ev.Num(pi, "ms") ?? 0;
        var firstDelivery = s.Deliveries.FirstOrDefault();
        DateTime? t0 = piEnd is { } end ? end - TimeSpan.FromMilliseconds(piMs)
            : firstDelivery is not null ? PlaySession.RequestStart(firstDelivery)
            : null;
        if (t0 is not { } zero)
        {
            return null;
        }

        double At(DateTime t) => Math.Round((t - zero).TotalMilliseconds);

        var steps = new JsonArray();
        double serverMs = 0;
        var gaps = new List<(string Label, double Ms)>();
        if (pi is not null)
        {
            steps.Add(Step("Play request", 0, piMs));
            serverMs += piMs;
            gaps.Add(("Jellyfin answering the play request", piMs));
        }

        var playlist = s.Deliveries.FirstOrDefault(d => (Ev.Str(d, "path") ?? string.Empty).EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        if (playlist is not null && PlaySession.RequestStart(playlist) is { } ps)
        {
            var ttfb = Ev.Num(playlist, "firstByteMs") ?? 0;
            steps.Add(Step("Playlist", At(ps), ttfb));
            serverMs += ttfb;
            gaps.Add(("Jellyfin making the playlist", ttfb));
        }

        // The init segment (-1.mp4) is where a transcode waits for FFmpeg to start: 18.5 s on a real 4K play, after
        // which segment 0 came back in 15 ms. Leaving it out put that wait on the app and the network.
        var init = s.Deliveries
            .Where(d => Ev.Num(d, "segment") is -1 && Ev.Num(d, "status") is 200 or 206)
            .Select(d => (D: d, Start: PlaySession.RequestStart(d)))
            .Where(x => x.Start is not null)
            .OrderBy(x => x.Start)
            .FirstOrDefault();
        if (init.D is not null && init.Start is { } initStart)
        {
            var ttfb = Ev.Num(init.D, "firstByteMs") ?? Ev.Num(init.D, "totalMs") ?? 0;
            steps.Add(Step("Transcoder start", At(initStart), ttfb));
            serverMs += ttfb;
            gaps.Add(("Jellyfin starting the transcoder", ttfb));
        }

        // The first piece of video: an HLS segment, or the first response of a direct stream.
        var video = s.Deliveries.FirstOrDefault(d => Ev.Num(d, "segment") is >= 0 && Ev.Num(d, "status") is 200 or 206)
                    ?? s.Deliveries.FirstOrDefault(d => Ev.Num(d, "segment") is null && !(Ev.Str(d, "path") ?? string.Empty).EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        DateTime? videoDone = null;
        if (video is not null && PlaySession.RequestStart(video) is { } vs)
        {
            var ttfb = Ev.Num(video, "firstByteMs") ?? 0;
            videoDone = Ev.Time(video);
            steps.Add(Step("First video", At(vs), ttfb));
            serverMs += ttfb;
            gaps.Add(("Jellyfin reading or encoding the first video", ttfb));
        }

        var playing = s.Reports.FirstOrDefault(r => Ev.Str(r, "kind") == "start");
        DateTime? playingAt = Ev.Time(playing);
        if (playingAt is { } p)
        {
            steps.Add(Step("Playing", At(p), null));
        }

        var total = playingAt is { } done ? At(done) : videoDone is { } vd ? At(vd) : (double?)null;
        if (total is { } tot)
        {
            gaps.Add(("the app and the network", Math.Max(0, tot - serverMs)));
        }

        var slowest = gaps.OrderByDescending(g => g.Ms).FirstOrDefault();
        return new JsonObject
        {
            ["totalMs"] = total,
            ["serverMs"] = Math.Round(serverMs),
            ["steps"] = steps,
            ["slowest"] = slowest.Label is null ? null : new JsonObject { ["what"] = slowest.Label, ["ms"] = Math.Round(slowest.Ms) },
        };
    }

    private static JsonObject Step(string name, double atMs, double? tookMs) => new()
    {
        ["step"] = name,
        ["atMs"] = atMs,
        ["serverMs"] = tookMs is null ? null : Math.Round(tookMs.Value),
    };
}
