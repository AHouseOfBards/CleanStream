using System.Text.Json.Nodes;
using Campground.Shared.Injection;
using Campground.Shared.Registry;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Probe;
using Jellyfin.Plugin.CleanStream.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

public class WebPlayerTests
{
    // Every combination, against the rule written out once: off unless the user is managed, the buffer setting is
    // on and CleanStream isn't Off; then Watch only reports, On applies.
    [Fact]
    public void The_buffer_changes_only_for_managed_users_with_the_setting_on_and_watch_only_never_applies()
    {
        var cases = 0;
        foreach (var mode in Enum.GetValues<CleanStreamMode>())
        {
            foreach (var managed in new[] { false, true })
            {
                foreach (var webBuffer in new[] { false, true })
                {
                    var expected = mode == CleanStreamMode.Off || !managed || !webBuffer ? BufferAction.Off
                        : mode == CleanStreamMode.On ? BufferAction.Apply : BufferAction.Watch;
                    Assert.True(expected == WebPlayer.Decide(mode, managed, webBuffer), $"{mode} managed={managed} buffer={webBuffer}");
                    cases++;
                }
            }
        }

        Assert.Equal(12, cases);
    }

    [Fact]
    public void A_report_keeps_only_known_fields_within_range()
    {
        var body = JsonNode.Parse("""
            {"playSessionId":"abc-123","bufferAheadSec":12.5,"bandwidthBps":40000000,"levelBitrate":17600000,
             "maxBufferSec":30,"action":"apply","waiting":2,"errors":1,"fatalError":"fragLoadError","droppedFrames":3,
             "isTv":false,"hlsVersion":"1.6.16","userId":"spoofed","remote":"203.0.113.9","note":"<script>"}
            """);
        var r = WebPlayer.Sanitize(body)!;

        Assert.Equal("abc-123", r["playSessionId"]!.GetValue<string>());
        Assert.Equal(12.5, r["bufferAheadSec"]!.GetValue<double>());
        Assert.Equal(40000000d, r["bandwidthBps"]!.GetValue<double>());
        Assert.Equal("apply", r["action"]!.GetValue<string>());
        Assert.Equal("fragLoadError", r["fatalError"]!.GetValue<string>());
        Assert.Equal("1.6.16", r["hlsVersion"]!.GetValue<string>());
        Assert.Null(r["isTv"]);

        // Who sent it comes from the token, never from the body; unknown fields are dropped.
        Assert.Null(r["userId"]);
        Assert.Null(r["remote"]);
        Assert.Null(r["note"]);
    }

    // A real play reported 45 errors and hls.js cut the buffer ceiling to 5.46 s; a bare count couldn't say which
    // errors. The kinds come through as hls.js names them, counted, at most 10.
    [Fact]
    public void A_report_keeps_the_kinds_of_error_with_their_counts()
    {
        var body = JsonNode.Parse("""
            {"playSessionId":"abc","errorDetails":{"bufferFullError":40,"bufferStalledError":5,"<x>":1,"fragLoadError":-2,"bufferAppendError":"many"}}
            """);
        var kinds = Assert.IsType<JsonObject>(WebPlayer.Sanitize(body)!["errorDetails"]);
        Assert.Equal(40d, kinds["bufferFullError"]!.GetValue<double>());
        Assert.Equal(5d, kinds["bufferStalledError"]!.GetValue<double>());
        Assert.Equal(2, kinds.Count);

        var many = new JsonObject();
        for (var i = 0; i < 30; i++)
        {
            many["kind" + (char)('a' + (i % 26)) + (char)('a' + (i / 26))] = 1;
        }

        var capped = Assert.IsType<JsonObject>(WebPlayer.Sanitize(new JsonObject { ["playSessionId"] = "abc", ["errorDetails"] = many })!["errorDetails"]);
        Assert.Equal(10, capped.Count);
    }

    [Theory]
    [InlineData("""{"playSessionId":"abc","bufferAheadSec":-5}""", "bufferAheadSec")]
    [InlineData("""{"playSessionId":"abc","bufferAheadSec":99999}""", "bufferAheadSec")]
    [InlineData("""{"playSessionId":"abc","bandwidthBps":"fast"}""", "bandwidthBps")]
    [InlineData("""{"playSessionId":"abc","action":"explode"}""", "action")]
    [InlineData("""{"playSessionId":"abc","fatalError":"<img src=x>"}""", "fatalError")]
    [InlineData("""{"playSessionId":"abc","hlsVersion":"1.6.16; rm"}""", "hlsVersion")]
    public void A_bad_value_is_dropped_not_kept(string json, string field)
    {
        var r = WebPlayer.Sanitize(JsonNode.Parse(json))!;
        Assert.Equal("abc", r["playSessionId"]!.GetValue<string>());
        Assert.Null(r[field]);
    }

    [Theory]
    [InlineData("""[1,2]""")]
    [InlineData("""{"bufferAheadSec":3}""")]
    [InlineData("""{"playSessionId":"a b"}""")]
    [InlineData("""{"playSessionId":""}""")]
    public void A_report_without_a_valid_play_session_is_refused(string json)
    {
        Assert.Null(WebPlayer.Sanitize(JsonNode.Parse(json)));
    }

    [Fact]
    public void Nothing_is_refused_as_no_report()
    {
        Assert.Null(WebPlayer.Sanitize(null));
    }

    [Fact]
    public void The_latest_player_report_shows_on_its_session()
    {
        var t0 = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var events = new List<JsonObject>
        {
            new() { ["kind"] = "progress", ["t"] = t0.ToString("O"), ["playSessionId"] = "ps", ["positionTicks"] = 0L, ["client"] = "Jellyfin Web", ["device"] = "Chrome", ["playMethod"] = "DirectStream" },
            new() { ["kind"] = "player", ["t"] = t0.AddSeconds(10).ToString("O"), ["playSessionId"] = "ps", ["bufferAheadSec"] = 4.0, ["action"] = "watch" },
            new() { ["kind"] = "player", ["t"] = t0.AddSeconds(20).ToString("O"), ["playSessionId"] = "ps", ["bufferAheadSec"] = 21.5, ["action"] = "apply" },
            new() { ["kind"] = "player", ["t"] = t0.AddSeconds(20).ToString("O"), ["playSessionId"] = "other", ["bufferAheadSec"] = 1.0 },
        };

        var sessions = SessionAnalyzer.Summarize(events, t0.AddSeconds(25));
        var ps = sessions.OfType<JsonObject>().Single(s => s["playSessionId"]!.GetValue<string>() == "ps");
        var player = Assert.IsType<JsonObject>(ps["player"]);
        Assert.Equal(21.5, player["bufferAheadSec"]!.GetValue<double>());
        Assert.Equal("apply", player["action"]!.GetValue<string>());
    }

    [Fact]
    public void The_plugin_registers_its_web_script_with_the_shared_injector()
    {
        CampgroundRegistry.Section(InjectionCoordinator.TagsSection).Clear();
        new PluginServiceRegistrator().RegisterServices(new ServiceCollection(), null!);

        var tags = CampgroundRegistry.Section(InjectionCoordinator.TagsSection).Values.OfType<IDictionary<string, object?>>().ToList();
        var ours = Assert.Single(tags, t => t["pluginId"] as string == PluginIds.CleanStream);
        Assert.Equal(WebScript.Path, ours["path"]);
    }

    [Fact]
    public void The_web_script_is_built_into_the_plugin()
    {
        var script = WebScript.Read();
        Assert.False(string.IsNullOrWhiteSpace(script));
        Assert.Contains("Campground", script, StringComparison.Ordinal);
    }
}
