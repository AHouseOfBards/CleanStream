using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Streams;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

public class FastStartTests
{
    // The input part of the command Jellyfin 12.2 built for the 4K remux that took 35 s to start (path replaced).
    private const string JellyfinArgs = "-analyzeduration 200M -probesize 1G -fflags +genpts -i file:\"D:\\Movies\\Film (2019)\\Film - 2160p.mkv\" -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 -codec:v:0 copy -start_at_zero -codec:a:0 libfdk_aac -ac 2 -ab 256000 -copyts -avoid_negative_ts disabled -f hls -max_delay 5000000 -hls_time 6 -hls_segment_type fmp4 -start_number 0 -y \"out.m3u8\"";

    private static readonly Guid Bard = Guid.Parse("11111111-2222-3333-4444-555555555555");

    // ---- the rules ----

    [Fact]
    public void Fast_start_is_only_for_managed_users_with_the_setting_on_and_watch_only_never_applies()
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
                    Assert.True(expected == FastStart.Decide(mode, managed, on), $"{mode} managed={managed} on={on}");
                    cases++;
                }
            }
        }

        Assert.Equal(12, cases);
    }

    [Fact]
    public void The_rewrite_changes_only_the_probe_time()
    {
        var r = FastStart.Rewrite(JellyfinArgs, 5);

        Assert.NotNull(r);
        Assert.Equal(200, r.Value.FromSec);
        Assert.StartsWith("-analyzeduration 5000000 -probesize 1G ", r.Value.Args, StringComparison.Ordinal);
        Assert.Equal(JellyfinArgs.Replace("-analyzeduration 200M ", "-analyzeduration 5000000 ", StringComparison.Ordinal), r.Value.Args);
    }

    [Theory]
    [InlineData("-analyzeduration 200000000 -i x", 200)]
    [InlineData("-analyzeduration 10M -i x", 10)]
    [InlineData("-analyzeduration 1G -i x", 1000)]
    [InlineData("-fflags +genpts -analyzeduration 30M -i x", 30)]
    public void The_rewrite_reads_ffmpegs_number_forms(string args, double fromSec)
    {
        var r = FastStart.Rewrite(args, 5);
        Assert.NotNull(r);
        Assert.Equal(fromSec, r.Value.FromSec);
        Assert.Contains("-analyzeduration 5000000 ", r.Value.Args, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-probesize 1G -i x")]                       // nothing to shorten
    [InlineData("-analyzeduration 3000000 -i x")]            // already shorter
    [InlineData("-analyzeduration 5M -i x")]                 // already the same
    [InlineData("-analyzeduration banana -i x")]             // not a number
    [InlineData("")]
    public void The_rewrite_leaves_commands_it_cannot_improve(string args)
    {
        Assert.Null(FastStart.Rewrite(args, 5));
    }

    [Fact]
    public void Only_the_first_probe_time_changes()
    {
        var r = FastStart.Rewrite("-analyzeduration 200M -i a.mkv -analyzeduration 200M -i b.sup", 5);
        Assert.NotNull(r);
        Assert.Equal("-analyzeduration 5000000 -i a.mkv -analyzeduration 200M -i b.sup", r.Value.Args);
    }

    [Fact]
    public void A_local_file_with_known_streams_is_safe()
    {
        Assert.Null(FastStart.WhyNot(Remux()));
    }

    [Fact]
    public void Each_unsafe_case_is_named()
    {
        var cases = new (string Name, Action<StreamState> Change)[]
        {
            ("over http", s => s.MediaSource.Protocol = MediaProtocol.Http),
            ("live stream id", s => s.MediaSource.LiveStreamId = "abc"),
            ("endless", s => s.MediaSource.IsInfiniteStream = true),
            ("no running time", s => s.RunTimeTicks = null),
            ("own probe time", s => s.MediaSource.AnalyzeDurationMs = 3000),
            ("ts container", s => s.MediaSource.Container = "ts"),
            ("no video details", s => s.VideoStream = null!),
            ("video without a codec", s => s.VideoStream.Codec = null),
            ("audio without a codec", s => s.AudioStream.Codec = null),
            ("picture subtitles burned in", s =>
            {
                s.SubtitleStream = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "PGSSUB", Index = 13 };
                s.SubtitleDeliveryMethod = SubtitleDeliveryMethod.Encode;
            }),
        };

        foreach (var (name, change) in cases)
        {
            var s = Remux();
            change(s);
            Assert.True(FastStart.WhyNot(s) is { Length: > 0 }, name);
        }
    }

    [Fact]
    public void Subtitles_that_need_no_picture_size_are_still_safe()
    {
        var text = Remux();
        text.SubtitleStream = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "subrip", Index = 5 };
        text.SubtitleDeliveryMethod = SubtitleDeliveryMethod.Encode;
        Assert.Null(FastStart.WhyNot(text));

        var pgsSentSeparately = Remux();
        pgsSentSeparately.SubtitleStream = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "PGSSUB", Index = 13 };
        pgsSentSeparately.SubtitleDeliveryMethod = SubtitleDeliveryMethod.External;
        Assert.Null(FastStart.WhyNot(pgsSentSeparately));

        var mp4 = Remux();
        mp4.MediaSource.Container = "mov,mp4,m4a,3gp,3g2,mj2";
        Assert.Null(FastStart.WhyNot(mp4));
    }

    // ---- the wrapper around Jellyfin's transcode manager ----

    [Fact]
    public async Task A_managed_user_with_mode_on_starts_with_the_short_look()
    {
        var (w, inner, events) = Wrapper(CleanStreamMode.On, managed: true);

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        var args = Assert.Single(inner.Started);
        Assert.StartsWith("-analyzeduration 5000000 ", args, StringComparison.Ordinal);
        var e = Assert.Single(events);
        Assert.Equal("stream", e.Kind);
        Assert.Equal("apply", (string?)e.Data["action"]);
        Assert.Equal(200, (double?)e.Data["probeSecFrom"]);
        Assert.Equal(5, (double?)e.Data["probeSecTo"]);
        Assert.Equal("ps1", (string?)e.Data["playSessionId"]);
    }

    [Fact]
    public async Task Watch_only_records_the_change_and_starts_jellyfins_own_command()
    {
        var (w, inner, events) = Wrapper(CleanStreamMode.WatchOnly, managed: true);

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
        var e = Assert.Single(events);
        Assert.Equal("watch", (string?)e.Data["action"]);
        Assert.Equal(200, (double?)e.Data["probeSecFrom"]);
    }

    [Theory]
    [InlineData(CleanStreamMode.On, false, true)]
    [InlineData(CleanStreamMode.On, true, false)]
    [InlineData(CleanStreamMode.Off, true, true)]
    public async Task Everyone_else_gets_jellyfins_command_and_nothing_is_recorded(CleanStreamMode mode, bool managed, bool fastStart)
    {
        var (w, inner, events) = Wrapper(mode, managed, fastStart);

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_slow_managed_user_check_starts_the_stock_way()
    {
        var (w, inner, _) = Wrapper(CleanStreamMode.On, managed: true, isManaged: async (_, ct) =>
        {
            await Task.Delay(TranscodeManagerWrapper.ManagedCheckBudget * 4, ct);
            return true;
        });

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
    }

    [Fact]
    public async Task A_failing_check_starts_the_stock_way()
    {
        var (w, inner, _) = Wrapper(CleanStreamMode.On, managed: true, isManaged: (_, _) => throw new InvalidOperationException("bonfire down"));

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
    }

    [Fact]
    public async Task A_failed_short_start_is_retried_the_stock_way_and_that_file_stays_stock()
    {
        var (w, inner, events) = Wrapper(CleanStreamMode.On, managed: true);
        inner.FailWhen = args => args.Contains("-analyzeduration 5000000", StringComparison.Ordinal);

        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(2, inner.Started.Count);
        Assert.StartsWith("-analyzeduration 5000000 ", inner.Started[0], StringComparison.Ordinal);
        Assert.Equal(JellyfinArgs, inner.Started[1]);
        Assert.Equal(("dev1", "ps1"), Assert.Single(inner.Killed));
        Assert.Contains("src1", w.FailedSources);

        // The next play of the same file starts the stock way, and says why.
        inner.Started.Clear();
        events.Clear();
        await w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());
        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
        Assert.Equal("failed here before", (string?)Assert.Single(events).Data["skipped"]);
    }

    [Fact]
    public async Task A_stock_start_that_fails_is_not_retried()
    {
        var (w, inner, _) = Wrapper(CleanStreamMode.On, managed: false);
        inner.FailWhen = _ => true;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            w.StartFfMpeg(Remux(), "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource()));
        Assert.Single(inner.Started);
        Assert.Empty(inner.Killed);
    }

    [Fact]
    public async Task An_unsafe_stream_is_recorded_with_its_reason_and_left_alone()
    {
        var (w, inner, events) = Wrapper(CleanStreamMode.On, managed: true);
        var s = Remux();
        s.MediaSource.Container = "ts";

        await w.StartFfMpeg(s, "out.m3u8", JellyfinArgs, Bard, TranscodingJobType.Hls, new CancellationTokenSource());

        Assert.Equal(JellyfinArgs, Assert.Single(inner.Started));
        Assert.True((string?)Assert.Single(events).Data["skipped"] is { Length: > 0 });
    }

    [Fact]
    public async Task Every_other_call_reaches_jellyfin()
    {
        var (w, inner, _) = Wrapper(CleanStreamMode.On, managed: true);

        w.PingTranscodingJob("ps1", true);
        await w.KillTranscodingJobs("dev1", "ps1", _ => true);
        w.GetTranscodingJob("ps1");
        w.GetTranscodingJob("out.m3u8", TranscodingJobType.Hls);
        w.OnTranscodeBeginRequest("out.m3u8", TranscodingJobType.Hls);
        (await w.LockAsync("out.m3u8", CancellationToken.None)).Dispose();

        Assert.Equal(new[] { "ping ps1", "kill dev1 ps1", "get ps1", "get out.m3u8", "begin out.m3u8", "lock out.m3u8" }, inner.Calls);
    }

    // ---- the dashboard ----

    [Fact]
    public void The_latest_stream_change_shows_on_its_session_even_before_playback_reports()
    {
        var t0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var events = new List<JsonObject>
        {
            new() { ["kind"] = "stream", ["t"] = t0.ToString("O"), ["playSessionId"] = "ps", ["change"] = "probe", ["action"] = "apply", ["probeSecFrom"] = 200.0, ["probeSecTo"] = 5.0 },
            new() { ["kind"] = "stream", ["t"] = t0.AddSeconds(1).ToString("O"), ["playSessionId"] = "other", ["change"] = "probe", ["action"] = "watch", ["skipped"] = "live" },
            new() { ["kind"] = "progress", ["t"] = t0.AddSeconds(3).ToString("O"), ["playSessionId"] = "ps", ["positionTicks"] = 0L, ["client"] = "Jellyfin Web", ["device"] = "Chrome", ["playMethod"] = "Transcode" },
            new() { ["kind"] = "stream", ["t"] = t0.AddSeconds(60).ToString("O"), ["playSessionId"] = "ps", ["change"] = "probe", ["action"] = "apply", ["skipped"] = "failed, retried the stock way" },
        };

        var sessions = Probe.SessionAnalyzer.Summarize(events, t0.AddSeconds(65)).OfType<JsonObject>().ToList();

        var ps = sessions.Single(s => (string?)s["playSessionId"] == "ps");
        Assert.Equal("failed, retried the stock way", (string?)Assert.IsType<JsonObject>(ps["stream"])["skipped"]);
        var other = sessions.Single(s => (string?)s["playSessionId"] == "other");
        Assert.Equal("live", (string?)Assert.IsType<JsonObject>(other["stream"])["skipped"]);
    }

    // ---- registration ----

    [Fact]
    public void The_wrapper_replaces_jellyfins_registration_and_wraps_the_same_type()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITranscodeManager, FakeManager>();

        Assert.True(ServiceDecorator.Decorate<ITranscodeManager>(services, (_, inner) => new TranscodeManagerWrapper(inner, (_, _) => { }, () => null, (_, _) => Task.FromResult(false))));

        using var sp = services.BuildServiceProvider();
        var w = Assert.IsType<TranscodeManagerWrapper>(sp.GetRequiredService<ITranscodeManager>());
        Assert.IsType<FakeManager>(w.Inner);
        Assert.Same(w, sp.GetRequiredService<ITranscodeManager>());
        Assert.Single(services, d => d.ServiceType == typeof(ITranscodeManager));
    }

    [Fact]
    public void Nothing_to_wrap_changes_nothing()
    {
        var services = new ServiceCollection();
        Assert.False(ServiceDecorator.Decorate<ITranscodeManager>(services, (_, inner) => inner));
        Assert.Empty(services);

        services.AddTransient<ITranscodeManager, FakeManager>();
        Assert.False(ServiceDecorator.Decorate<ITranscodeManager>(services, (_, inner) => inner));
        Assert.Equal(ServiceLifetime.Transient, Assert.Single(services).Lifetime);
    }

    [Fact]
    public void A_wrapper_that_cannot_be_built_leaves_jellyfins_own()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITranscodeManager, FakeManager>();
        ServiceDecorator.Decorate<ITranscodeManager>(services, (_, _) => throw new InvalidOperationException("broken"));

        using var sp = services.BuildServiceProvider();
        Assert.IsType<FakeManager>(sp.GetRequiredService<ITranscodeManager>());
    }

    [Fact]
    public void The_plugin_wraps_jellyfins_transcode_manager()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITranscodeManager, FakeManager>();

        new PluginServiceRegistrator().RegisterServices(services, null!);

        using var sp = services.BuildServiceProvider();
        var w = Assert.IsType<TranscodeManagerWrapper>(sp.GetRequiredService<ITranscodeManager>());
        Assert.IsType<FakeManager>(w.Inner);
    }

    // ---- helpers ----

    private static StreamState Remux()
    {
        var s = new StreamState(null!, TranscodingJobType.Hls, null!)
        {
            Request = new VideoRequestDto { DeviceId = "dev1", PlaySessionId = "ps1" },
            IsInputVideo = true,
            RunTimeTicks = TimeSpan.FromMinutes(181).Ticks,
            MediaSource = new MediaSourceInfo
            {
                Id = "src1",
                Protocol = MediaProtocol.File,
                Container = "mkv",
                Path = "D:\\Movies\\Film (2019)\\Film - 2160p.mkv",
            },
            VideoStream = new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160, Index = 0 },
            AudioStream = new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd", Channels = 8, Index = 1 },
        };
        return s;
    }

    private static (TranscodeManagerWrapper W, FakeManager Inner, List<(string Kind, JsonObject Data)> Events) Wrapper(
        CleanStreamMode mode,
        bool managed,
        bool fastStart = true,
        Func<Guid, CancellationToken, Task<bool>>? isManaged = null)
    {
        var inner = new FakeManager();
        var events = new List<(string, JsonObject)>();
        var config = new PluginConfiguration { Mode = mode, FastStart = fastStart, ManagedUserIds = new[] { Bard.ToString() } };
        var w = new TranscodeManagerWrapper(
            inner,
            (kind, data) => events.Add((kind, data)),
            () => config,
            isManaged ?? ((id, _) => Task.FromResult(managed && id == Bard)));
        return (w, inner, events);
    }

    private sealed class FakeManager : ITranscodeManager
    {
        public List<string> Started { get; } = new();

        public List<(string, string?)> Killed { get; } = new();

        public List<string> Calls { get; } = new();

        public Func<string, bool> FailWhen { get; set; } = _ => false;

        public Task<TranscodingJob> StartFfMpeg(StreamState state, string outputPath, string commandLineArguments, Guid userId, TranscodingJobType transcodingJobType, CancellationTokenSource cancellationTokenSource, string? workingDirectory = null)
        {
            Started.Add(commandLineArguments);
            if (FailWhen(commandLineArguments))
            {
                throw new InvalidOperationException("FFmpeg exited with code 1");
            }

            return Task.FromResult(new TranscodingJob(NullLogger<TranscodingJob>.Instance) { PlaySessionId = state.Request.PlaySessionId });
        }

        public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
        {
            Killed.Add((deviceId, playSessionId));
            Calls.Add($"kill {deviceId} {playSessionId}");
            return Task.CompletedTask;
        }

        public TranscodingJob? GetTranscodingJob(string playSessionId)
        {
            Calls.Add("get " + playSessionId);
            return null;
        }

        public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type)
        {
            Calls.Add("get " + path);
            return null;
        }

        public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => Calls.Add("ping " + playSessionId);

        public void ReportTranscodingProgress(TranscodingJob job, StreamState state, TimeSpan? transcodingPosition, float? framerate, double? percentComplete, long? bytesTranscoded, int? bitRate) => Calls.Add("progress");

        public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type)
        {
            Calls.Add("begin " + path);
            return null;
        }

        public void OnTranscodeEndRequest(TranscodingJob job) => Calls.Add("end");

        public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken)
        {
            Calls.Add("lock " + outputPath);
            return ValueTask.FromResult<IDisposable>(new MemoryStream());
        }
    }
}
