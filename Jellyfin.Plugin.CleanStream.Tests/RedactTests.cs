using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

public class RedactTests
{
    [Theory]
    [InlineData("?api_key=abc123&x=1", "?api_key=[redacted]&x=1")]
    [InlineData("?ApiKey=abc123", "?ApiKey=[redacted]")]
    [InlineData("\"AccessToken\":\"tok\"", "\"AccessToken\":\"[redacted]\"")]
    [InlineData("\"token\": \"secret\"", "\"token\": \"[redacted]\"")]
    [InlineData("X-Emby-Token: q1", "X-Emby-Token: [redacted]")]
    [InlineData("MediaBrowser Token=\\u0022zzz\\u0022", "MediaBrowser Token=\\u0022[redacted]\\u0022")]
    // The 0.1.0.0 leak: JSON writes & as &, so a digit sits right before the name.
    [InlineData("MinSegments=1\\u0026ApiKey=807792fa\\u0026Tag=b9", "MinSegments=1\\u0026ApiKey=[redacted]\\u0026Tag=b9")]
    public void RemovesSecrets(string input, string expected) => Assert.Equal(expected, ProbeLog.Redact(input));

    [Theory]
    [InlineData("PlaySessionId=0e83&TranscodeReasons=x")]
    [InlineData("\"TokenType\":\"Bearer\"")]
    [InlineData("\"PlaybackToken\":\"x\"")]
    [InlineData("tokens=5")]
    public void LeavesOtherTextAlone(string input) => Assert.Equal(input, ProbeLog.Redact(input));

    // Coordination #61: a key name inside a camelCase word went out in clear, and so did any key CleanStream's
    // own pattern didn't list. The secret must be gone, whatever marker replaces it.
    [Theory]
    [InlineData("{\"apiToken\":\"s3cret-1\"}", "s3cret-1")]
    [InlineData("{\"deviceAccessToken\":\"s3cret-2\"}", "s3cret-2")]
    [InlineData("{\"Password\":\"hunter two\"}", "hunter two")]
    [InlineData("{\"PinCode\":\"4321\"}", "4321")]
    [InlineData("Authorization: Bearer s3cret-3", "s3cret-3")]
    [InlineData("{\"user\":\"someone@example.org\"}", "someone@example.org")]
    public void RemovesSecretsThePatternUsedToMiss(string input, string secret) => Assert.DoesNotContain(secret, ProbeLog.Redact(input));

    [Fact]
    public void RedactsARealSerialisedTranscodeUrl()
    {
        var json = new JsonObject { ["transcodingUrl"] = "/videos/x/master.m3u8?MediaSourceId=1&ApiKey=deadbeef&Tag=2" }.ToJsonString();
        var clean = ProbeLog.Redact(json);
        Assert.DoesNotContain("deadbeef", clean);
        Assert.Contains("[redacted]", clean);
    }
}
