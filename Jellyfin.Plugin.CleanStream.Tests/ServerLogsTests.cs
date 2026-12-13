using Jellyfin.Plugin.CleanStream.Diagnosis;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>Jellyfin's log around an incident, read from files in the format Jellyfin 12 writes.</summary>
public sealed class ServerLogsTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cs-logs-" + Guid.NewGuid().ToString("N"));

    public ServerLogsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Finds_warnings_and_errors_within_the_window_in_any_time_zone()
    {
        // The server writes local time with its offset: 21:00:10 +01:00 is 20:00:10 UTC.
        File.WriteAllLines(Path.Combine(_dir, "log_20261212.log"), new[]
        {
            "[2026-12-12 20:59:00.000 +01:00] [ERR] [12] Emby.Server: too early",
            "[2026-12-12 21:00:05.123 +01:00] [INF] [12] Emby.Server: just information",
            "[2026-12-12 21:00:10.456 +01:00] [ERR] [33] MediaBrowser.MediaEncoding: Error reading E:\\Movies 1\\x.mkv",
            "System.IO.IOException: The device is not ready",
            "[2026-12-12 21:00:20.000 +01:00] [WRN] [7] Emby.Server: Slow response from 203.0.113.9 for someone@example.org",
            "[2026-12-12 21:01:00.000 +01:00] [ERR] [12] Emby.Server: too late",
        });

        var lines = ServerLogs.ErrorsNear(_dir, At, TimeSpan.FromSeconds(30));

        Assert.Equal(2, lines.Count);
        Assert.Equal("ERR", lines[0]!["level"]!.GetValue<string>());
        Assert.Contains("Error reading", lines[0]!["message"]!.GetValue<string>());
        Assert.Equal("2026-12-12T20:00:10.4560000Z", lines[0]!["t"]!.GetValue<string>());
        var warning = lines[1]!["message"]!.GetValue<string>();
        Assert.DoesNotContain("203.0.113.9", warning);
        Assert.DoesNotContain("someone@example.org", warning);
    }

    [Fact]
    public void A_missing_folder_gives_nothing() => Assert.Empty(ServerLogs.ErrorsNear(Path.Combine(_dir, "nope"), At, TimeSpan.FromSeconds(30)));

    [Fact]
    public void Finds_the_ffmpeg_log_of_the_media_source()
    {
        var mine = Path.Combine(_dir, "FFmpeg.Transcode-2026-12-12_20-58-00_0f1e2d3c4b5a69788796a5b4c3d2e1f0_ab12cd34.log");
        var other = Path.Combine(_dir, "FFmpeg.Transcode-2026-12-12_20-59-00_11111111111111111111111111111111_ab12cd34.log");
        foreach (var f in new[] { mine, other })
        {
            File.WriteAllText(f, "ffmpeg");
            File.SetCreationTimeUtc(f, At.AddMinutes(-2));
            File.SetLastWriteTimeUtc(f, At);
        }

        Assert.Equal(Path.GetFileName(mine), ServerLogs.FfmpegLogFor(_dir, "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", At));
        Assert.Null(ServerLogs.FfmpegLogFor(_dir, "22222222222222222222222222222222", At));
    }
}
