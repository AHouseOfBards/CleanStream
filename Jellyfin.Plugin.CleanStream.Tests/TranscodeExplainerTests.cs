using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using MediaBrowser.Model.Session;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>"Why is this transcoding?": Jellyfin's reasons in plain words, with the fix the file allows.</summary>
public class TranscodeExplainerTests
{
    // Every member of the TranscodeReason in the Jellyfin package this build references, one by one.
    public static TheoryData<string> Reasons()
    {
        var data = new TheoryData<string>();
        foreach (var name in Enum.GetNames<TranscodeReason>())
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void Every_reason_Jellyfin_has_is_explained_with_a_fix(string reason)
    {
        Assert.Contains(reason, TranscodeExplainer.Known);
        var e = (JsonObject)TranscodeExplainer.Explain(reason, Movie(), new[] { Movie() }, null)[0]!;
        Assert.False(string.IsNullOrWhiteSpace(e["why"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(e["fix"]!.GetValue<string>()));
        Assert.DoesNotContain("Jellyfin gave the reason", e["why"]!.GetValue<string>());
    }

    [Fact]
    public void The_reason_list_has_no_name_Jellyfin_lacks()
    {
        var names = Enum.GetNames<TranscodeReason>();
        Assert.All(TranscodeExplainer.Known, k => Assert.Contains(k, names));
    }

    [Fact]
    public void Each_reason_in_the_flags_string_gets_its_own_line()
    {
        var list = TranscodeExplainer.Explain("ContainerNotSupported, AudioCodecNotSupported", Movie(), null, null);
        Assert.Equal(new[] { "ContainerNotSupported", "AudioCodecNotSupported" }, list.Select(x => x!["reason"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData(null)]
    public void No_reason_gives_no_lines(string? reasons) => Assert.Empty(TranscodeExplainer.Explain(reasons, Movie(), null, null));

    [Fact]
    public void A_burned_in_PGS_subtitle_names_the_text_track_in_the_same_language()
    {
        var info = Request(subtitleIndex: 3);
        var fix = Fix("SubtitleCodecNotSupported", Movie(), info);
        Assert.Contains("SUBRIP", fix);
        Assert.Contains("eng", fix);
    }

    [Fact]
    public void TrueHD_names_the_AC3_track_in_the_same_language()
    {
        var fix = Fix("AudioCodecNotSupported", Movie(), Request(audioIndex: 1));
        Assert.Contains("AC3", fix);
        Assert.DoesNotContain("TRUEHD", fix);
    }

    [Fact]
    public void HDR_points_at_the_SDR_version_when_there_is_one()
    {
        var hdr = Movie();
        var sdr = Movie("v2", "1080p SDR", "SDR", 1080);
        var e = (JsonObject)TranscodeExplainer.Explain("VideoRangeTypeNotSupported", hdr, new[] { hdr, sdr }, null)[0]!;
        Assert.Contains("1080p SDR", e["fix"]!.GetValue<string>());
    }

    [Fact]
    public void A_bitrate_over_the_apps_setting_says_both_numbers()
    {
        var e = (JsonObject)TranscodeExplainer.Explain("ContainerBitrateExceedsLimit", Movie(), null, Request(maxBitrate: 8_000_000))[0]!;
        Assert.Contains("8 Mbps", e["why"]!.GetValue<string>());
        Assert.Contains("62.5 Mbps", e["why"]!.GetValue<string>());
    }

    [Fact]
    public void A_reason_this_version_does_not_know_is_still_listed()
    {
        var e = (JsonObject)TranscodeExplainer.Explain("SomethingNew", Movie(), null, null)[0]!;
        Assert.Equal("SomethingNew", e["reason"]!.GetValue<string>());
    }

    private static string Fix(string reason, JsonObject source, JsonObject info)
        => TranscodeExplainer.Explain(reason, source, new[] { source }, info)[0]!["fix"]!.GetValue<string>();

    private static JsonObject Request(int? audioIndex = null, int? subtitleIndex = null, int? maxBitrate = null) => new()
    {
        ["kind"] = "playbackinfo",
        ["request"] = new JsonObject
        {
            ["itemId"] = "x",
            ["playbackInfoDto"] = new JsonObject { ["AudioStreamIndex"] = audioIndex, ["SubtitleStreamIndex"] = subtitleIndex, ["MaxStreamingBitrate"] = maxBitrate },
        },
    };

    // A 4K HDR film: TrueHD and AC-3 English audio, PGS and SRT English subtitles. Shaped as PlaybackInfoProbe writes it.
    private static JsonObject Movie(string id = "v1", string name = "2160p", string range = "HDR10", int height = 2160) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["container"] = "mkv",
        ["bitrate"] = 62_500_000,
        ["defaultAudioIndex"] = 1,
        ["video"] = new JsonObject { ["codec"] = "hevc", ["profile"] = "Main 10", ["level"] = 153, ["bitDepth"] = 10, ["codecTag"] = "hev1", ["range"] = range, ["fps"] = 23.976, ["width"] = 3840, ["height"] = height },
        ["audio"] = new JsonArray
        {
            new JsonObject { ["index"] = 1, ["codec"] = "truehd", ["channels"] = 8, ["language"] = "eng" },
            new JsonObject { ["index"] = 2, ["codec"] = "ac3", ["channels"] = 6, ["language"] = "eng" },
        },
        ["subtitles"] = new JsonArray
        {
            new JsonObject { ["index"] = 3, ["codec"] = "PGSSUB", ["language"] = "eng", ["text"] = false },
            new JsonObject { ["index"] = 4, ["codec"] = "subrip", ["language"] = "eng", ["text"] = true },
        },
    };
}
