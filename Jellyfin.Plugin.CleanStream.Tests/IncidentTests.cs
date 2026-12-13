using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using Jellyfin.Plugin.CleanStream.Probe;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>
/// Incident capture, startup breakdown, failure fingerprints and drives, run on event sequences shaped as the probe
/// writes them (PlaybackInfoProbe, DeliveryMeter, SessionWatcher).
/// </summary>
public class IncidentTests
{
    private static readonly DateTime T0 = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = T0.AddHours(1);

    // ---- incidents --------------------------------------------------------------------------------------------

    [Fact]
    public void A_slow_disk_shows_up_as_slow_reads_on_its_drive()
    {
        var slow = new Play("ps-e", @"E:\Movies 1\Film (2020)\Film.mkv").Segments(0, 20, ttfbMs: i => i == 5 ? 15000 : 40).Progress(0, 120);
        var fine = new Play("ps-d", @"D:\Movies 2\Other.mkv", start: T0.AddMinutes(10)).Segments(0, 20, ttfbMs: _ => 30).Progress(0, 120);
        var sessions = PlaySession.Group(slow.Events.Concat(fine.Events));

        var incidents = IncidentDetector.Find(sessions, Later, TimeSpan.FromSeconds(30));

        var i = Assert.Single(incidents);
        Assert.Equal(IncidentDetector.Triggers.SlowRead, Ev.Str(i, "trigger"));
        Assert.Equal(IncidentDetector.Causes.Storage, Ev.Str(i, "cause"));
        Assert.Equal("E:", Ev.Str(i, "drive"));
        Assert.Equal("ps-e", Ev.Str(i, "playSessionId"));

        var drives = Drives.Summary(sessions, incidents);
        Assert.Equal("E:", drives[0]!["drive"]!.GetValue<string>());
        Assert.Equal(1, drives[0]!["incidents"]!.GetValue<int>());
        Assert.Equal("D:", drives[1]!["drive"]!.GetValue<string>());
        Assert.Equal(0, drives[1]!["incidents"]!.GetValue<int>());
        Assert.True(drives[0]!["firstByteP95Ms"]!.GetValue<double>() > drives[1]!["firstByteP95Ms"]!.GetValue<double>());
    }

    [Fact]
    public void A_transcoded_session_blames_the_encoder_not_the_disk()
    {
        var p = new Play("ps-t", @"E:\Movies 1\Film.mkv", transcoded: true).Segments(0, 20, ttfbMs: i => i == 4 ? 9000 : 300, segSec: 3).Progress(0, 60);
        var i = Assert.Single(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero));
        Assert.Equal(IncidentDetector.Causes.Transcoder, Ev.Str(i, "cause"));
    }

    [Fact]
    public void A_stall_is_found_with_its_cause_and_whether_the_viewer_gave_up()
    {
        var p = new Play("ps-s", @"E:\Movies 1\Film.mkv")
            .Segments(0, 10, ttfbMs: i => i == 9 ? 7000 : 40)
            .Report("progress", 50, 50).Report("progress", 60, 60).Report("progress", 70, 60).Report("progress", 80, 60)
            .Report("stop", 95, 60, completed: false);

        var stall = Assert.Single(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "stall");
        Assert.Equal(IncidentDetector.Causes.Storage, Ev.Str(stall, "cause"));
        Assert.True(Ev.Bool(stall, "viewerStopped"));
        Assert.Equal(20, Ev.Num(stall, "stalledSeconds"));
        Assert.Contains("1:00", Ev.Str(stall, "summary"));
    }

    [Fact]
    public void A_paused_player_is_not_a_stall()
    {
        var p = new Play("ps-p", @"E:\Movies 1\Film.mkv").Segments(0, 10, ttfbMs: _ => 40)
            .Report("progress", 50, 50).Report("progress", 60, 60, paused: true).Report("progress", 70, 60, paused: true).Report("progress", 80, 70);
        Assert.Empty(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero));
    }

    [Fact]
    public void Late_requests_with_quick_answers_blame_the_network()
    {
        // Segments every 6 s, then 15 s apart: the server answers at once but the app asks late.
        var p = new Play("ps-n", @"D:\Movies 2\Film.mkv").Segments(0, 6, ttfbMs: _ => 30);
        foreach (var n in new[] { 6, 7, 8 })
        {
            p.Segment(n, 36 + ((n - 5) * 15), 30);
        }

        p.Report("progress", 70, 70).Report("progress", 80, 70);
        var stall = Assert.Single(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "stall");
        Assert.Equal(IncidentDetector.Causes.Network, Ev.Str(stall, "cause"));
    }

    [Fact]
    public void Errors_in_one_burst_are_one_incident()
    {
        var p = new Play("ps-x", @"E:\Movies 1\Film.mkv").Segments(0, 5, ttfbMs: _ => 40);
        p.Segment(5, 40, 40, status: 500).Segment(5, 45, 40, status: 500).Segment(5, 55, 40, status: 500);
        var e = Assert.Single(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "error");
        Assert.Equal("500", Ev.Str(e, "statuses"));
        Assert.Equal(IncidentDetector.Causes.Storage, Ev.Str(e, "cause"));
        Assert.Contains("3 video requests", Ev.Str(e, "summary"));
    }

    [Fact]
    public void A_failed_start_names_what_the_app_never_played()
    {
        var ok1 = new Play("ok1", @"D:\a.mkv", codecTag: "avc1", codec: "h264", start: T0).Segments(0, 30, _ => 30).Progress(0, 150);
        var ok2 = new Play("ok2", @"D:\b.mkv", codecTag: "avc1", codec: "h264", start: T0.AddMinutes(5)).Segments(0, 30, _ => 30).Progress(0, 150);
        var bad = new Play("bad", @"D:\c.mkv", codecTag: "hev1", codec: "hevc", start: T0.AddMinutes(10))
            .Report("start", 1, 0).Report("stop", 4, 0, completed: false);

        var all = PlaySession.Group(ok1.Events.Concat(ok2.Events).Concat(bad.Events));
        var f = Assert.Single(IncidentDetector.Find(all, Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "failed-start");
        var suspects = ((JsonArray)f["suspects"]!).Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("video.codecTag=hev1", suspects);
        Assert.Contains("video.codec=hevc", suspects);
        Assert.DoesNotContain(suspects, s => s.StartsWith("audio.", StringComparison.Ordinal));
        Assert.Equal("Retag the video to hvc1 (no re-encoding)", Ev.Str(f, "wouldTry"));
        Assert.Equal(2, Ev.Num(f, "comparedWith"));
    }

    [Fact]
    public void With_nothing_to_compare_a_failed_start_has_no_suspects()
    {
        var bad = new Play("bad", @"D:\c.mkv", codecTag: "hev1", codec: "hevc").Report("start", 1, 0).Report("stop", 4, 0, completed: false);
        var f = Assert.Single(IncidentDetector.Find(PlaySession.Group(bad.Events), Later, TimeSpan.Zero));
        Assert.Empty((JsonArray)f["suspects"]!);
        Assert.Null(Ev.Str(f, "wouldTry"));
    }

    [Fact]
    public void Starting_the_same_title_again_within_two_minutes_is_a_restart()
    {
        var first = new Play("ps-1", @"E:\Movies 1\Film.mkv").Segments(0, 10, _ => 40).Progress(0, 60).Report("stop", 65, 60, completed: false);
        var again = new Play("ps-2", @"E:\Movies 1\Film.mkv", start: T0.AddSeconds(105)).Segments(10, 15, _ => 40).Progress(60, 90);
        var r = Assert.Single(IncidentDetector.Find(PlaySession.Group(first.Events.Concat(again.Events)), Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "restart");
        Assert.Equal("ps-2", Ev.Str(r, "playSessionId"));
        Assert.Equal("ps-1", Ev.Str(r, "previousPlaySessionId"));
    }

    [Fact]
    public void A_title_played_to_the_end_and_started_again_is_not_a_restart()
    {
        var first = new Play("ps-1", @"E:\Movies 1\Film.mkv").Segments(0, 10, _ => 40).Progress(0, 60).Report("stop", 65, 60, completed: true);
        var again = new Play("ps-2", @"E:\Movies 1\Film.mkv", start: T0.AddSeconds(105)).Segments(0, 5, _ => 40).Progress(0, 30);
        Assert.DoesNotContain(IncidentDetector.Find(PlaySession.Group(first.Events.Concat(again.Events)), Later, TimeSpan.Zero), x => Ev.Str(x, "trigger") == "restart");
    }

    [Fact]
    public void Ids_are_stable_and_recent_incidents_wait_to_settle()
    {
        var p = new Play("ps-e", @"E:\x.mkv").Segments(0, 20, i => i == 5 ? 15000 : 40).Progress(0, 120);
        var sessions = PlaySession.Group(p.Events);
        var a = IncidentDetector.Find(sessions, Later, TimeSpan.FromSeconds(30));
        var b = IncidentDetector.Find(sessions, Later.AddMinutes(5), TimeSpan.FromSeconds(30));
        Assert.Equal(a.Select(x => Ev.Str(x, "id")), b.Select(x => Ev.Str(x, "id")));

        // Segment 5 starts 32 s in and its slow answer ends 47 s in: with a 30 s settle time it counts from 77 s.
        Assert.Empty(IncidentDetector.Find(sessions, T0.AddSeconds(76), TimeSpan.FromSeconds(30)));
        Assert.Single(IncidentDetector.Find(sessions, T0.AddSeconds(78), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void An_incident_carries_the_requests_and_progress_around_it()
    {
        var p = new Play("ps-e", @"E:\x.mkv").Segments(0, 40, i => i == 35 ? 15000 : 40).Progress(0, 240);
        var i = Assert.Single(IncidentDetector.Find(PlaySession.Group(p.Events), Later, TimeSpan.Zero));
        var requests = (JsonArray)i["requests"]!;
        Assert.Equal(30, requests.Count);
        Assert.Contains(requests, r => Ev.Num((JsonObject)r!, "firstByteMs") == 15000);
        Assert.NotEmpty((JsonArray)i["progress"]!);
        Assert.Equal(@"E:\x.mkv", Ev.Str(i, "path"));
    }

    // ---- startup breakdown ------------------------------------------------------------------------------------

    [Fact]
    public void The_startup_breakdown_finds_the_slow_step()
    {
        var p = new Play("ps-st", @"E:\x.mkv", playbackInfoMs: 150);
        p.Playlist(atMs: 400, ttfbMs: 80).SegmentAt(0, atMs: 900, ttfbMs: 2500, totalMs: 2600).Report("start", 4.0, 0);
        var b = StartupBreakdown.Build(PlaySession.Group(p.Events).Single())!;
        Assert.Equal(4000, Ev.Num(b, "totalMs"));
        Assert.Equal(2730, Ev.Num(b, "serverMs"));
        Assert.Equal("Jellyfin reading or encoding the first video", Ev.Str(Ev.Obj(b, "slowest"), "what"));
        Assert.Equal(new[] { "Play request", "Playlist", "First video", "Playing" }, ((JsonArray)b["steps"]!).Select(s => s!["step"]!.GetValue<string>()));
    }

    [Fact]
    public void A_start_slowed_by_the_app_or_network_says_so()
    {
        var p = new Play("ps-st", @"E:\x.mkv", playbackInfoMs: 100);
        p.Playlist(atMs: 300, ttfbMs: 20).SegmentAt(0, atMs: 400, ttfbMs: 30, totalMs: 6000).Report("start", 9.0, 0);
        var b = StartupBreakdown.Build(PlaySession.Group(p.Events).Single())!;
        Assert.Equal("the app and the network", Ev.Str(Ev.Obj(b, "slowest"), "what"));
    }

    // A real 4K play (2026-12-12): the init segment (-1.mp4) waited 18.5 s on Jellyfin starting the transcoder, then
    // segment 0 came back in 15 ms. The breakdown skipped the init segment and blamed the app and the network.
    [Fact]
    public void A_slow_transcoder_start_on_the_init_segment_is_the_servers_time()
    {
        var p = new Play("ps-st", @"Z:\x.mkv", playbackInfoMs: 90);
        p.Playlist(atMs: 500, ttfbMs: 100).SegmentAt(-1, atMs: 900, ttfbMs: 18500, totalMs: 18570).SegmentAt(0, atMs: 19500, ttfbMs: 15, totalMs: 20).Report("start", 20.0, 0);
        var b = StartupBreakdown.Build(PlaySession.Group(p.Events).Single())!;
        Assert.Equal("Jellyfin starting the transcoder", Ev.Str(Ev.Obj(b, "slowest"), "what"));
        Assert.Equal(new[] { "Play request", "Playlist", "Transcoder start", "First video", "Playing" }, ((JsonArray)b["steps"]!).Select(s => s!["step"]!.GetValue<string>()));
        Assert.True(Ev.Num(b, "serverMs") >= 18500);
    }

    // ---- drives and libraries ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"E:\Movies 1\x.mkv", "E:")]
    [InlineData("e:/Movies/x.mkv", "E:")]
    [InlineData(@"\\nas\media\Movies\x.mkv", @"\\nas\media")]
    [InlineData("/mnt/disk1/Movies/x.mkv", "/mnt/disk1")]
    [InlineData("/media/x.mkv", "/media")]
    [InlineData("smb://nas/share/x.mkv", "smb://nas/share")]
    [InlineData("", null)]
    [InlineData("relative/x.mkv", null)]
    public void The_drive_is_the_volume_part_of_the_path(string path, string? drive) => Assert.Equal(drive, Drives.DriveOf(path));

    [Fact]
    public void The_library_is_the_longest_folder_match()
    {
        var libs = new List<(string, IReadOnlyList<string>)>
        {
            ("Movies", new[] { @"E:\Movies 1", @"F:\Movies 2" }),
            ("4K", new[] { @"E:\Movies 1\4K" }),
        };
        Assert.Equal("4K", Drives.LibraryOf(@"E:\Movies 1\4K\x.mkv", libs));
        Assert.Equal("Movies", Drives.LibraryOf(@"e:/movies 1/x.mkv", libs));
        Assert.Null(Drives.LibraryOf(@"E:\Movies 10\x.mkv", libs));
    }

    // ---- builder ----------------------------------------------------------------------------------------------

    /// <summary>One play session's events, with times in seconds from its start.</summary>
    private sealed class Play
    {
        private readonly string _id;
        private readonly DateTime _start;
        private readonly bool _transcoded;
        private double _segSec = 6;

        public Play(string id, string path, DateTime? start = null, bool transcoded = false, string codecTag = "avc1", string codec = "h264", double playbackInfoMs = 120)
        {
            _id = id;
            _start = start ?? T0;
            _transcoded = transcoded;
            Events.Add(new JsonObject
            {
                ["kind"] = "playbackinfo",
                ["t"] = _start.AddMilliseconds(playbackInfoMs).ToString("O"),
                ["ms"] = playbackInfoMs,
                ["playSessionId"] = id,
                ["userId"] = "u1",
                ["request"] = new JsonObject { ["itemId"] = "item-1" },
                ["response"] = new JsonObject
                {
                    ["playSessionId"] = id,
                    ["mediaSources"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "ms1", ["name"] = "1080p", ["path"] = path, ["container"] = "mkv", ["bitrate"] = 8_000_000,
                            ["transcodeReasons"] = transcoded ? "ContainerBitrateExceedsLimit" : "0", ["defaultAudioIndex"] = 1,
                            ["video"] = new JsonObject { ["codec"] = codec, ["codecTag"] = codecTag, ["bitDepth"] = 8, ["range"] = "SDR", ["height"] = 1080 },
                            ["audio"] = new JsonArray { new JsonObject { ["index"] = 1, ["codec"] = "ac3", ["channels"] = 6, ["language"] = "eng" } },
                        },
                    },
                },
            });
        }

        public List<JsonObject> Events { get; } = new();

        public Play Segments(int from, int to, Func<int, double> ttfbMs, double segSec = 6)
        {
            _segSec = segSec;
            for (var n = from; n < to; n++)
            {
                Segment(n, (n - from) * segSec + 2, ttfbMs(n));
            }

            return this;
        }

        public Play Segment(int n, double atSec, double ttfbMs, int status = 200) => SegmentAt(n, atSec * 1000, ttfbMs, ttfbMs + 50, status);

        public Play SegmentAt(int n, double atMs, double ttfbMs, double totalMs, int status = 200)
        {
            Events.Add(new JsonObject
            {
                ["kind"] = "delivery", ["t"] = _start.AddMilliseconds(atMs + totalMs).ToString("O"), ["playSessionId"] = _id,
                ["mediaSourceId"] = "ms1", ["path"] = $"/videos/item-1/hls1/main/{n}.mp4", ["segment"] = n, ["status"] = status,
                ["bytes"] = 4_000_000, ["firstByteMs"] = ttfbMs, ["totalMs"] = totalMs, ["segmentSeconds"] = _segSec,
            });
            return this;
        }

        public Play Playlist(double atMs, double ttfbMs)
        {
            Events.Add(new JsonObject
            {
                ["kind"] = "delivery", ["t"] = _start.AddMilliseconds(atMs + ttfbMs + 5).ToString("O"), ["playSessionId"] = _id,
                ["path"] = "/videos/item-1/main.m3u8", ["status"] = 200, ["bytes"] = 20_000, ["firstByteMs"] = ttfbMs, ["totalMs"] = ttfbMs + 5,
            });
            return this;
        }

        public Play Progress(double fromSec, double toSec)
        {
            Report("start", 1, fromSec);
            for (var s = 10.0; s <= toSec - fromSec; s += 10)
            {
                Report("progress", s, fromSec + s);
            }

            return this;
        }

        public Play Report(string kind, double atSec, double positionSec, bool paused = false, bool? completed = null)
        {
            var o = new JsonObject
            {
                ["kind"] = kind, ["t"] = _start.AddSeconds(atSec).ToString("O"), ["playSessionId"] = _id, ["userId"] = "u1",
                ["client"] = "Jellyfin Web", ["device"] = "Chrome", ["itemId"] = "item-1", ["item"] = "Film", ["mediaSourceId"] = "ms1",
                ["positionTicks"] = (long)(positionSec * 1e7), ["paused"] = paused,
                ["playMethod"] = _transcoded ? "Transcode" : "DirectStream",
            };
            if (_transcoded)
            {
                o["transcode"] = new JsonObject { ["videoDirect"] = false, ["reasons"] = "ContainerBitrateExceedsLimit" };
            }

            if (completed is { } c)
            {
                o["playedToCompletion"] = c;
            }

            Events.Add(o);
            return this;
        }
    }
}
