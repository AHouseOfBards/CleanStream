using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Streams;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

public class LadderTests
{
    private const string Psid = "e20c7cffe48d4348be9e1b050e0558a3";

    // Jellyfin 12.2's master playlist for a 4K HDR HEVC remux in Chrome (ids and key replaced): the copied original
    // first, then Jellyfin's SDR HEVC and H.264 fallbacks at the same bandwidth.
    private const string Main = "main.m3u8?DeviceId=dev1&MediaSourceId=00000000000000000000000000000001&VideoCodec=hevc,h264,vp9,av1&AudioCodec=aac&AudioStreamIndex=1&VideoBitrate=119616000&AudioBitrate=384000&MaxFramerate=23.976025&SegmentContainer=mp4&MinSegments=1&PlaySessionId=" + Psid + "&ApiKey=X&TranscodingMaxAudioChannels=2&RequireAvc=false&EnableAudioVbrEncoding=true&Tag=0000000000000000000000000000000a&hevc-level=153&hevc-videobitdepth=10&hevc-profile=main10&hevc-rangetype=SDR,HDR10,HLG&TranscodeReasons=ContainerNotSupported,AudioCodecNotSupported";
    private const string MainInf = "#EXT-X-STREAM-INF:BANDWIDTH=38056428,AVERAGE-BANDWIDTH=38056428,VIDEO-RANGE=PQ,CODECS=\"hvc1.2.4.L153.B0,mp4a.40.2\",RESOLUTION=3840x2160,FRAME-RATE=23.976";
    private const string SdrHevcInf = "#EXT-X-STREAM-INF:BANDWIDTH=38056428,AVERAGE-BANDWIDTH=38056428,VIDEO-RANGE=SDR,CODECS=\"hvc1.2.4.L150.B0,mp4a.40.2\",RESOLUTION=3840x2160,FRAME-RATE=23.976";
    private const string SdrHevc = "main.m3u8?DeviceId=dev1&MediaSourceId=00000000000000000000000000000001&VideoCodec=hevc&AudioCodec=aac&AudioStreamIndex=1&VideoBitrate=119616000&PlaySessionId=" + Psid + "&hevc-profile=main&AllowVideoStreamCopy=false";
    private const string SdrAvcInf = "#EXT-X-STREAM-INF:BANDWIDTH=38056428,AVERAGE-BANDWIDTH=38056428,VIDEO-RANGE=SDR,CODECS=\"avc1.424029,mp4a.40.2\",RESOLUTION=3840x2160,FRAME-RATE=23.976";
    private const string SdrAvc = "main.m3u8?DeviceId=dev1&MediaSourceId=00000000000000000000000000000001&VideoCodec=h264&AudioCodec=aac&AudioStreamIndex=1&VideoBitrate=119616000&PlaySessionId=" + Psid + "&AllowVideoStreamCopy=false";

    private static readonly string Master = string.Join("\n", "#EXTM3U", MainInf, Main, SdrHevcInf, SdrHevc, SdrAvcInf, SdrAvc) + "\n";

    private static readonly Guid Bard = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

    // ---- the rules ----

    [Fact]
    public void Steps_are_only_for_managed_users_with_the_setting_on_and_watch_only_never_applies()
    {
        var cases = 0;
        foreach (var mode in Enum.GetValues<CleanStreamMode>())
        {
            foreach (var managed in new[] { false, true })
            {
                foreach (var on in new[] { false, true })
                {
                    var expected = mode == CleanStreamMode.Off || !managed || !on ? StreamAction.Off
                        : mode == CleanStreamMode.On ? StreamAction.Apply : StreamAction.Watch;
                    Assert.True(expected == Ladder.Decide(mode, managed, on), $"{mode} managed={managed} on={on}");
                    cases++;
                }
            }
        }

        Assert.Equal(12, cases);
    }

    [Theory]
    [InlineData(Chrome, true)]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36 Edg/141.0.0.0", true)]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0", true)]
    [InlineData("Mozilla/5.0 (Linux; Android 15; Pixel 8; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/141.0.0.0 Mobile Safari/537.36", true)]
    [InlineData("Jellyfin for Android/2.7.3 (Linux;Android 17) AndroidXMedia3/1.8.0", true)]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15", false)]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1", false)]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/141.0 Mobile/15E148 Safari/604.1", false)]
    [InlineData("Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/94.0.4606.128 Safari/537.36 WebAppManager", false)]
    [InlineData("Mozilla/5.0 (SMART-TV; LINUX; Tizen 7.0) AppleWebKit/537.36 (KHTML, like Gecko) 94.0.4606.31/7.0 TV Safari/537.36", false)]
    [InlineData("Swiftfin/1.3 (iOS 18.0) AppleCoreMedia/1.0.0", false)]
    [InlineData("", false)]
    public void Steps_go_only_to_players_that_switch_between_them(string userAgent, bool fits)
    {
        Assert.Equal(fits, Ladder.ClientFits(userAgent));
    }

    [Fact]
    public void A_step_session_id_names_its_base_and_bitrate()
    {
        Assert.True(Ladder.IsRung(Psid + "-cs16000", out var b, out var kbps));
        Assert.Equal(Psid, b);
        Assert.Equal(16000, kbps);

        foreach (var notOne in new[] { Psid, Psid + "-cs", Psid + "-csx", "-cs16000", null, "" })
        {
            Assert.False(Ladder.IsRung(notOne, out _, out _), notOne ?? "null");
        }
    }

    [Fact]
    public void An_hdr_remux_gets_hevc_steps_labelled_like_the_original()
    {
        var plan = Ladder.Plan(Master, hevcEncoding: true, tonemapping: true);

        Assert.NotNull(plan);
        Assert.Equal("hevc", plan.Codec);
        Assert.Equal(38056428, plan.MainBandwidth);

        // 40 Mbps is too close to the original's 38 to be worth a step.
        var expected = new (int Mbps10, int W, int H)[] { (250, 3840, 2160), (160, 1920, 1080), (100, 1920, 1080), (65, 1280, 720), (40, 1280, 720), (25, 854, 480) };
        Assert.Equal(expected.Length, plan.Rungs.Count);
        var lines = plan.Playlist.Split('\n');
        for (var i = 0; i < expected.Length; i++)
        {
            var (mbps10, w, h) = expected[i];
            var bps = mbps10 * 100_000;
            var rung = plan.Rungs[i];
            Assert.Equal((bps, w, h, Psid + "-cs" + (bps / 1000)), (rung.Bps, rung.Width, rung.Height, rung.PlaySessionId));

            // The step's lines come straight after the original's, in order.
            var inf = lines[3 + (2 * i)];
            var url = lines[4 + (2 * i)];
            Assert.Equal($"#EXT-X-STREAM-INF:BANDWIDTH={bps},AVERAGE-BANDWIDTH={bps},VIDEO-RANGE=PQ,CODECS=\"hvc1.2.4.L153.B0,mp4a.40.2\",RESOLUTION={w}x{h},FRAME-RATE=23.976", inf);
            var q = Query(url);
            Assert.Equal("hevc", q["VideoCodec"]);
            Assert.Equal((bps - 320_000).ToString(), q["VideoBitrate"]);
            Assert.Equal(w.ToString(), q["MaxWidth"]);
            Assert.Equal(h.ToString(), q["MaxHeight"]);
            Assert.Equal("false", q["AllowVideoStreamCopy"]);
            Assert.Equal(rung.PlaySessionId, q["PlaySessionId"]);
            Assert.Equal("3", q["SegmentLength"]);

            // Everything else in the original's request is kept.
            Assert.Equal("1", q["AudioStreamIndex"]);
            Assert.Equal("main10", q["hevc-profile"]);
            Assert.Equal("SDR,HDR10,HLG", q["hevc-rangetype"]);

            // The same step again, labelled SDR, for players on an SDR screen: hls.js then picks Jellyfin's SDR set
            // and would find no steps in it. Same encode, same URL.
            var sdrInf = lines[3 + (2 * expected.Length) + (2 * i)];
            var sdrUrl = lines[4 + (2 * expected.Length) + (2 * i)];
            Assert.Equal(inf.Replace("VIDEO-RANGE=PQ", "VIDEO-RANGE=SDR", StringComparison.Ordinal), sdrInf);
            Assert.Equal(url, sdrUrl);
        }

        // The original keeps its place and its request, in 3 s segments; Jellyfin's fallbacks are untouched.
        Assert.Equal(MainInf, lines[1]);
        Assert.Equal(Main + "&SegmentLength=3", lines[2]);
        Assert.Equal(new[] { SdrHevcInf, SdrHevc, SdrAvcInf, SdrAvc }, lines.Skip(3 + (4 * expected.Length)).Take(4));
        Assert.Equal("#EXTM3U", lines[0]);
    }

    [Fact]
    public void An_sdr_original_gets_each_step_once()
    {
        var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=12000000,AVERAGE-BANDWIDTH=12000000,VIDEO-RANGE=SDR,CODECS=\"hvc1.1.4.L120.B0,mp4a.40.2\",RESOLUTION=1920x1080\nmain.m3u8?PlaySessionId=" + Psid + "\n";

        var plan = Ladder.Plan(master, true, false);

        Assert.NotNull(plan);
        Assert.Equal(3, plan.Rungs.Count);
        Assert.Equal(1 + 3, Regex.Matches(plan.Playlist, "EXT-X-STREAM-INF").Count);
        Assert.DoesNotContain("VIDEO-RANGE=PQ", plan.Playlist, StringComparison.Ordinal);
    }

    [Fact]
    public void An_sdr_h264_original_gets_h264_steps()
    {
        var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=12000000,AVERAGE-BANDWIDTH=12000000,VIDEO-RANGE=SDR,CODECS=\"avc1.640028,mp4a.40.2\",RESOLUTION=1920x800,FRAME-RATE=23.976\nmain.m3u8?VideoCodec=h264&AudioBitrate=192000&PlaySessionId=" + Psid + "\n";

        var plan = Ladder.Plan(master, hevcEncoding: false, tonemapping: false);

        Assert.NotNull(plan);
        Assert.Equal("h264", plan.Codec);
        Assert.Equal(new[] { 6_500_000, 4_000_000, 2_500_000 }, plan.Rungs.Select(r => r.Bps));
        Assert.Equal(new[] { (1280, 534), (1280, 534), (854, 356) }, plan.Rungs.Select(r => (r.Width, r.Height)));
        var url = plan.Playlist.Split('\n')[4];
        Assert.Equal("h264", Query(url)["VideoCodec"]);
        Assert.Equal((6_500_000 - 192_000).ToString(), Query(url)["VideoBitrate"]);
    }

    [Fact]
    public void A_dolby_vision_first_variant_is_passed_over_for_the_basic_one()
    {
        var dovi = "#EXT-X-STREAM-INF:BANDWIDTH=38056428,AVERAGE-BANDWIDTH=38056428,VIDEO-RANGE=PQ,CODECS=\"dvh1.08.06,mp4a.40.2\",RESOLUTION=3840x2160\nmain.m3u8?PlaySessionId=" + Psid + "&dovi=1";
        var master = "#EXTM3U\n" + dovi + "\n" + string.Join("\n", MainInf, Main) + "\n";

        var plan = Ladder.Plan(master, true, true);

        Assert.NotNull(plan);
        var lines = plan.Playlist.Split('\n');
        Assert.Equal(dovi.Split('\n'), lines.Skip(1).Take(2));
        Assert.Contains("CODECS=\"hvc1.2.4.L153.B0", lines[5], StringComparison.Ordinal);
    }

    [Fact]
    public void Supplemental_codecs_are_not_copied_to_steps()
    {
        var inf = MainInf + ",SUPPLEMENTAL-CODECS=\"dvh1.08.06/db1p\"";
        var plan = Ladder.Plan("#EXTM3U\n" + inf + "\n" + Main + "\n", true, true);

        Assert.NotNull(plan);
        var lines = plan.Playlist.Split('\n');
        Assert.Equal(inf, lines[1]);
        Assert.DoesNotContain("SUPPLEMENTAL", lines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void A_low_bitrate_original_gets_no_steps_but_still_3_s_segments()
    {
        var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=3000000,AVERAGE-BANDWIDTH=3000000,VIDEO-RANGE=SDR,CODECS=\"avc1.640028,mp4a.40.2\",RESOLUTION=1280x720\nmain.m3u8?PlaySessionId=" + Psid + "\n";

        var plan = Ladder.Plan(master, true, true);

        Assert.NotNull(plan);
        Assert.Empty(plan.Rungs);
        Assert.EndsWith("&SegmentLength=3", plan.Playlist.Split('\n')[2], StringComparison.Ordinal);
    }

    [Fact]
    public void A_segment_length_the_app_chose_is_kept_and_used_for_the_steps()
    {
        var plan = Ladder.Plan(Master.Replace("&MinSegments=1&", "&SegmentLength=2&MinSegments=1&", StringComparison.Ordinal), true, true);

        Assert.NotNull(plan);
        var lines = plan.Playlist.Split('\n');
        Assert.Single(Regex.Matches(lines[2], "SegmentLength="));
        Assert.Equal("2", Query(lines[2])["SegmentLength"]);
        Assert.Equal("2", Query(lines[4])["SegmentLength"]);
    }

    [Fact]
    public void Each_case_without_steps_is_named()
    {
        var cases = new (string Name, string Master, bool Hevc, bool Tonemap)[]
        {
            ("hevc encoding off", Master, false, true),
            ("tone mapping off for hdr", Master, true, false),
            ("no play session", Master.Replace("&PlaySessionId=" + Psid, string.Empty, StringComparison.Ordinal), true, true),
            ("already has steps", Master.Replace(Psid, Psid + "-cs16000", StringComparison.Ordinal), true, true),
            ("no variants", "#EXTM3U\n", true, true),
            ("not a playlist", "<html>", true, true),
            ("av1 original", Master.Replace("hvc1.2.4.L153.B0", "av01.0.13M.10", StringComparison.Ordinal), true, true),
            ("only transcoded variants", string.Join("\n", "#EXTM3U", SdrAvcInf, SdrAvc), true, true),
        };

        foreach (var (name, master, hevc, tonemap) in cases)
        {
            Assert.True(Ladder.Plan(master, hevc, tonemap) is null, name);
            Assert.True(Ladder.WhyNot(master, hevc, tonemap) is { Length: > 0 }, name);
        }

        Assert.Null(Ladder.WhyNot(Master, true, true));
    }

    // ---- the middleware, driven through a real HttpContext ----

    [Fact]
    public async Task A_managed_user_in_chrome_gets_the_steps()
    {
        var (rw, events) = Rewriter(CleanStreamMode.On, managed: true);
        var ctx = Request("/videos/0468ade9-643b-2712-8643-db674f8453e7/master.m3u8", Chrome);

        await rw.Invoke(ctx, () => Jellyfin(ctx, Master));

        var body = Body(ctx);
        Assert.Equal(Ladder.Plan(Master, true, true)!.Playlist, body);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), ctx.Response.ContentLength);
        var e = Assert.Single(events);
        Assert.Equal(("stream", "ladder", "apply"), (e.Kind, (string?)e.Data["change"], (string?)e.Data["action"]));
        Assert.Equal(new[] { 25.0, 16, 10, 6.5, 4, 2.5 }, e.Data["rungsMbps"]!.AsArray().Select(n => (double)n!));
        Assert.Equal(Psid, (string?)e.Data["playSessionId"]);
    }

    [Fact]
    public async Task Watch_only_records_the_steps_and_sends_jellyfins_playlist()
    {
        var (rw, events) = Rewriter(CleanStreamMode.WatchOnly, managed: true);
        var ctx = Request("/Videos/abc/master.m3u8", Chrome);

        await rw.Invoke(ctx, () => Jellyfin(ctx, Master));

        Assert.Equal(Master, Body(ctx));
        Assert.Equal("watch", (string?)Assert.Single(events).Data["action"]);
    }

    [Theory]
    [InlineData(CleanStreamMode.On, false, true, Chrome, "/videos/abc/master.m3u8", "GET", 200)]   // not managed
    [InlineData(CleanStreamMode.On, true, false, Chrome, "/videos/abc/master.m3u8", "GET", 200)]   // setting off
    [InlineData(CleanStreamMode.Off, true, true, Chrome, "/videos/abc/master.m3u8", "GET", 200)]   // mode off
    [InlineData(CleanStreamMode.On, true, true, "Swiftfin/1.3 AppleCoreMedia/1.0.0", "/videos/abc/master.m3u8", "GET", 200)]
    [InlineData(CleanStreamMode.On, true, true, Chrome, "/videos/abc/main.m3u8", "GET", 200)]
    [InlineData(CleanStreamMode.On, true, true, Chrome, "/videos/abc/master.m3u8", "HEAD", 200)]
    [InlineData(CleanStreamMode.On, true, true, Chrome, "/videos/abc/master.m3u8", "GET", 500)]
    public async Task Everything_else_passes_through_untouched(CleanStreamMode mode, bool managed, bool ladder, string ua, string path, string method, int status)
    {
        var (rw, events) = Rewriter(mode, managed, ladder);
        var ctx = Request(path, ua);
        ctx.Request.Method = method;
        var called = false;

        await rw.Invoke(ctx, () =>
        {
            called = true;
            ctx.Response.StatusCode = status;
            return Jellyfin(ctx, Master);
        });

        Assert.True(called);
        Assert.Equal(Master, Body(ctx));
        Assert.True(events.Count == 0 || (string?)events[0].Data["action"] != "apply");
    }

    [Fact]
    public async Task A_playlist_without_room_for_steps_is_recorded_with_its_reason()
    {
        var (rw, events) = Rewriter(CleanStreamMode.On, managed: true, hevc: false);
        var ctx = Request("/videos/abc/master.m3u8", Chrome);

        await rw.Invoke(ctx, () => Jellyfin(ctx, Master));

        Assert.Equal(Master, Body(ctx));
        Assert.True((string?)Assert.Single(events).Data["skipped"] is { Length: > 0 });
    }

    [Fact]
    public async Task A_playlist_too_big_to_be_jellyfins_is_passed_on_unread()
    {
        var (rw, events) = Rewriter(CleanStreamMode.On, managed: true);
        var ctx = Request("/videos/abc/master.m3u8", Chrome);
        var big = Master + string.Concat(Enumerable.Repeat("#EXT-X-COMMENT:" + new string('x', 1000) + "\n", 300));

        await rw.Invoke(ctx, () => Jellyfin(ctx, big));

        Assert.Equal(big, Body(ctx));
        Assert.Empty(events);
    }

    [Fact]
    public async Task An_error_while_planning_sends_jellyfins_playlist()
    {
        var config = new PluginConfiguration { Mode = CleanStreamMode.On, Ladder = true };
        var rw = new MasterPlaylistRewriter(
            (_, _) => { },
            () => config,
            (_, _) => Task.FromResult(true),
            () => throw new InvalidOperationException("encoding options unreadable"));
        var ctx = Request("/videos/abc/master.m3u8", Chrome);

        await rw.Invoke(ctx, () => Jellyfin(ctx, Master));

        Assert.Equal(Master, Body(ctx));
        Assert.Equal(Encoding.UTF8.GetByteCount(Master), ctx.Response.ContentLength);
    }

    [Fact]
    public async Task A_managed_check_that_hangs_counts_as_not_managed()
    {
        var events = new List<(string, JsonObject)>();
        var config = new PluginConfiguration { Mode = CleanStreamMode.On, Ladder = true };
        var never = new TaskCompletionSource<bool>();
        var rw = new MasterPlaylistRewriter(
            (k, d) => events.Add((k, d)),
            () => config,
            (_, _) => never.Task,
            () => new EncodingOptions { AllowHevcEncoding = true, EnableTonemapping = true });
        var ctx = Request("/videos/abc/master.m3u8", Chrome);

        var invoke = rw.Invoke(ctx, () => Jellyfin(ctx, Master));
        Assert.Same(invoke, await Task.WhenAny(invoke, Task.Delay(TimeSpan.FromSeconds(3))));

        Assert.Equal(Master, Body(ctx));
        Assert.Empty(events);
    }

    // ---- the dashboard ----

    [Fact]
    public void The_steps_show_on_their_session_next_to_the_fast_start()
    {
        var t0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var events = new List<JsonObject>
        {
            new() { ["kind"] = "stream", ["t"] = t0.ToString("O"), ["playSessionId"] = Psid, ["change"] = "ladder", ["action"] = "apply", ["rungsMbps"] = new JsonArray(25.0, 16.0) },
            new() { ["kind"] = "stream", ["t"] = t0.AddSeconds(1).ToString("O"), ["playSessionId"] = Psid, ["change"] = "probe", ["action"] = "apply", ["probeSecFrom"] = 200.0, ["probeSecTo"] = 5.0 },
            new() { ["kind"] = "delivery", ["t"] = t0.AddSeconds(3).ToString("O"), ["playSessionId"] = Psid, ["path"] = "/videos/x/hls1/main/4.mp4", ["segment"] = 4, ["stepKbps"] = 16000, ["status"] = 200, ["bytes"] = 6_000_000L, ["totalMs"] = 300.0 },
        };

        var s = Assert.Single(Probe.SessionAnalyzer.Summarize(events, t0.AddSeconds(10)).OfType<JsonObject>());

        Assert.Equal("probe", (string?)Assert.IsType<JsonObject>(s["stream"])["change"]);
        Assert.Equal("ladder", (string?)Assert.IsType<JsonObject>(s["ladder"])["change"]);
        Assert.Equal(16000, (int?)s["stepKbps"]);
    }

    // ---- one FFmpeg per viewer ----

    [Fact]
    public async Task Starting_a_step_stops_the_other_steps_of_that_play_session()
    {
        var (w, inner) = Wrapper();

        await Start(w, Psid);
        Assert.Empty(inner.Killed);

        await Start(w, Psid + "-cs16000");
        Assert.Equal(new[] { Psid }, inner.TakeKilled());

        await Start(w, Psid + "-cs6500");
        Assert.Equal(new[] { Psid, Psid + "-cs16000" }, inner.TakeKilled().Order());

        await Start(w, Psid);
        Assert.Equal(new[] { Psid + "-cs16000", Psid + "-cs6500" }, inner.TakeKilled().Order());

        // Another viewer's session is never touched.
        await Start(w, "other");
        Assert.Empty(inner.TakeKilled());
    }

    [Fact]
    public async Task Stopping_the_play_session_stops_its_steps_but_a_step_stopping_leaves_the_rest()
    {
        var (w, inner) = Wrapper();
        await Start(w, Psid + "-cs16000");
        await Start(w, Psid + "-cs6500");
        inner.TakeKilled();

        await w.KillTranscodingJobs("dev1", Psid + "-cs6500", _ => false);
        Assert.Equal(new[] { Psid + "-cs6500" }, inner.TakeKilled());

        await w.KillTranscodingJobs("dev1", Psid, _ => true);
        Assert.Equal(new[] { Psid, Psid + "-cs16000", Psid + "-cs6500" }, inner.TakeKilled().Order());
    }

    [Fact]
    public async Task A_ping_for_the_play_session_reaches_its_steps()
    {
        var (w, inner) = Wrapper();
        await Start(w, Psid + "-cs16000");
        inner.Calls.Clear();

        w.PingTranscodingJob(Psid, true);
        w.PingSteps(Psid, false);

        Assert.Equal(new[] { "ping " + Psid, "ping " + Psid + "-cs16000", "ping " + Psid + "-cs16000" }, inner.Calls);
    }

    // ---- helpers ----

    private static Dictionary<string, string> Query(string url)
        => url[(url.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty);

    private static DefaultHttpContext Request(string path, string userAgent)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString("?PlaySessionId=" + Psid + "&MediaSourceId=00000000000000000000000000000001");
        ctx.Request.Headers.UserAgent = userAgent;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    // What Jellyfin does further down the pipeline: authenticates, then writes the playlist with its length.
    private static async Task Jellyfin(HttpContext ctx, string playlist)
    {
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", Bard.ToString()) }, "test"));
        var bytes = Encoding.UTF8.GetBytes(playlist);
        ctx.Response.ContentLength = bytes.Length;
        if (ctx.Response.StatusCode == 0)
        {
            ctx.Response.StatusCode = 200;
        }

        await ctx.Response.Body.WriteAsync(bytes);
    }

    private static string Body(HttpContext ctx)
    {
        var ms = (MemoryStream)ctx.Response.Body;
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static (MasterPlaylistRewriter Rw, List<(string Kind, JsonObject Data)> Events) Rewriter(CleanStreamMode mode, bool managed, bool ladder = true, bool hevc = true)
    {
        var events = new List<(string, JsonObject)>();
        var config = new PluginConfiguration { Mode = mode, Ladder = ladder };
        var rw = new MasterPlaylistRewriter(
            (k, d) => events.Add((k, d)),
            () => config,
            (id, _) => Task.FromResult(managed && id == Bard),
            () => new EncodingOptions { AllowHevcEncoding = hevc, EnableTonemapping = true });
        return (rw, events);
    }

    private static (TranscodeManagerWrapper W, StepManager Inner) Wrapper()
    {
        var inner = new StepManager();
        var config = new PluginConfiguration { Mode = CleanStreamMode.On };
        return (new TranscodeManagerWrapper(inner, (_, _) => { }, () => config, (_, _) => Task.FromResult(false)), inner);
    }

    private static Task Start(TranscodeManagerWrapper w, string psid)
    {
        var s = new StreamState(null!, TranscodingJobType.Hls, null!)
        {
            Request = new VideoRequestDto { DeviceId = "dev1", PlaySessionId = psid },
            IsInputVideo = true,
            RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
            MediaSource = new MediaSourceInfo { Id = "src1", Protocol = MediaProtocol.File, Container = "mkv" },
            VideoStream = new MediaStream { Type = MediaStreamType.Video, Codec = "hevc" },
        };
        return w.StartFfMpeg(s, "out.m3u8", "-analyzeduration 200M -i x", Guid.Empty, TranscodingJobType.Hls, new CancellationTokenSource());
    }

    private sealed class StepManager : ITranscodeManager
    {
        public List<string> Killed { get; } = new();

        public List<string> Calls { get; } = new();

        public string[] TakeKilled()
        {
            var k = Killed.ToArray();
            Killed.Clear();
            return k;
        }

        public Task<TranscodingJob> StartFfMpeg(StreamState state, string outputPath, string commandLineArguments, Guid userId, TranscodingJobType transcodingJobType, CancellationTokenSource cancellationTokenSource, string? workingDirectory = null)
            => Task.FromResult(new TranscodingJob(NullLogger<TranscodingJob>.Instance) { PlaySessionId = state.Request.PlaySessionId });

        public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
        {
            Killed.Add(playSessionId ?? "(all)");
            return Task.CompletedTask;
        }

        public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => Calls.Add("ping " + playSessionId);

        public TranscodingJob? GetTranscodingJob(string playSessionId) => null;

        public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => null;

        public void ReportTranscodingProgress(TranscodingJob job, StreamState state, TimeSpan? transcodingPosition, float? framerate, double? percentComplete, long? bytesTranscoded, int? bitRate)
        {
        }

        public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => null;

        public void OnTranscodeEndRequest(TranscodingJob job)
        {
        }

        public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) => ValueTask.FromResult<IDisposable>(new MemoryStream());
    }
}
