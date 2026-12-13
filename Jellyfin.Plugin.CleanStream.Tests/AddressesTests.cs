using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>Decision G6: the probe log keeps a keyed hash of each address, not the address.</summary>
public class AddressesTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("a test key, not the server's");

    // The same keyed hash shape as Campground.Shared's IpHasher, with a fixed key.
    private static string Hash(IPAddress ip) => "ip:" + Convert.ToHexString(HMACSHA256.HashData(Key, ip.GetAddressBytes()), 0, 12).ToLowerInvariant();

    private static JsonObject Delivery(string remote, string forwarded) => new() { ["remote"] = remote, ["forwardedFor"] = forwarded, ["kind"] = "delivery" };

    [Fact]
    public void No_address_is_left_in_the_event()
    {
        var e = Delivery("127.0.0.1", "203.0.113.9, 192.0.2.44");
        Addresses.Protect(e, Hash, keepReal: false);
        var text = e.ToJsonString();
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("203.0.113.9", text);
        Assert.DoesNotContain("192.0.2.44", text);
    }

    [Fact]
    public void The_same_address_gives_the_same_hash_and_different_ones_differ()
    {
        var a = Delivery("198.51.100.4", string.Empty);
        var b = Delivery("198.51.100.4", string.Empty);
        var c = Delivery("198.51.100.5", string.Empty);
        foreach (var e in new[] { a, b, c })
        {
            Addresses.Protect(e, Hash, keepReal: false);
        }

        Assert.StartsWith("ip:", a["remote"]!.GetValue<string>());
        Assert.Equal(a["remote"]!.GetValue<string>(), b["remote"]!.GetValue<string>());
        Assert.NotEqual(a["remote"]!.GetValue<string>(), c["remote"]!.GetValue<string>());
    }

    [Fact]
    public void A_local_proxy_is_still_seen_after_hashing()
    {
        var e = Delivery("127.0.0.1", "203.0.113.9");
        Addresses.Protect(e, Hash, keepReal: false);
        Assert.True(e["viaProxy"]!.GetValue<bool>());
        Assert.Equal("loopback", e["network"]!.GetValue<string>());

        // And the analyzer reads it: the same events with hashed addresses still count as behind a proxy.
        var events = new List<JsonObject>
        {
            Seg(0, "2026-12-12T10:00:00Z"), Seg(1, "2026-12-12T10:00:06Z"),
        };
        foreach (var d in events)
        {
            Addresses.Protect(d, Hash, keepReal: false);
        }

        var summary = (JsonObject)SessionAnalyzer.Summarize(events, DateTime.Parse("2026-12-12T10:00:10Z").ToUniversalTime())[0]!;
        Assert.True(summary["behindProxy"]!.GetValue<bool>());
    }

    [Fact]
    public void A_session_endpoint_with_a_port_is_hashed_too()
    {
        var e = new JsonObject { ["remote"] = "203.0.113.9:51234" };
        Addresses.Protect(e, Hash, keepReal: false);
        Assert.DoesNotContain("203.0.113.9", e.ToJsonString());
        Assert.Equal("public", e["network"]!.GetValue<string>());
    }

    [Fact]
    public void Protecting_twice_changes_nothing()
    {
        var e = Delivery("127.0.0.1", "203.0.113.9");
        Addresses.Protect(e, Hash, keepReal: false);
        var once = e.ToJsonString();
        Addresses.Protect(e, Hash, keepReal: false);
        Assert.Equal(once, e.ToJsonString());
    }

    [Fact]
    public void A_hash_that_fails_still_leaves_no_address()
    {
        var e = Delivery("203.0.113.9", "203.0.113.10");
        Addresses.Protect(e, _ => throw new CryptographicException("no key"), keepReal: false);
        Assert.DoesNotContain("203.0.113", e.ToJsonString());
    }

    [Fact]
    public void The_admin_can_keep_real_addresses()
    {
        var e = Delivery("203.0.113.9", string.Empty);
        Addresses.Protect(e, Hash, keepReal: true);
        Assert.Equal("203.0.113.9", e["remote"]!.GetValue<string>());
    }

    [Fact]
    public void Older_log_files_are_rewritten_without_addresses()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cs-addr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var old = Path.Combine(dir, "2026-11-01.jsonl");
            var untouched = Path.Combine(dir, "2026-11-02.jsonl");
            File.WriteAllLines(old, new[] { Delivery("203.0.113.9", "198.51.100.7").ToJsonString(), "not json", "{\"kind\":\"start\"}" });
            File.WriteAllLines(untouched, new[] { "{\"kind\":\"start\"}" });
            var stamp = new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(old, stamp);
            File.SetLastWriteTimeUtc(untouched, stamp);

            Assert.Equal(1, ProbeLogFiles.ProtectAddresses(dir, Hash));
            var text = File.ReadAllText(old);
            Assert.DoesNotContain("203.0.113.9", text);
            Assert.DoesNotContain("198.51.100.7", text);
            Assert.Contains("not json", text);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(old));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(untouched));
            Assert.Equal(0, ProbeLogFiles.ProtectAddresses(dir, Hash));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static JsonObject Seg(int n, string t) => new()
    {
        ["kind"] = "delivery", ["t"] = t, ["playSessionId"] = "ps1", ["segment"] = n, ["status"] = 200,
        ["bytes"] = 4_000_000, ["totalMs"] = 50.0, ["remote"] = "127.0.0.1", ["forwardedFor"] = "203.0.113.9",
    };
}
