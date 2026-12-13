using System.Net;
using System.Text.Json.Nodes;
using Campground.Shared.Privacy;
using Campground.Shared.Storage;

namespace Jellyfin.Plugin.CleanStream.Probe;

/// <summary>
/// What the probe log keeps of a client's address (decision G6). By default a keyed hash per server, so two events
/// from the same address still match and nothing in the log is an address. The admin can keep real addresses for
/// troubleshooting.
/// </summary>
public static class Addresses
{
    /// <summary>The event fields that hold addresses: the connection, and the X-Forwarded-For chain.</summary>
    public static readonly string[] Fields = { "remote", "forwardedFor" };

    /// <summary>What an address becomes when the hash key can't be read: still not the address.</summary>
    public const string Unhashable = "[ip]";

    /// <summary>
    /// Rewrites the address fields of one event in place. Adds <c>viaProxy</c> (the connection came from this machine
    /// carrying X-Forwarded-For) and <c>network</c> (loopback, private or public) first, because the analysis needs
    /// those and can't read them from a hash. A value that isn't an address (already hashed, empty) is left alone, so
    /// running it twice changes nothing.
    /// </summary>
    public static void Protect(JsonObject e, Func<IPAddress, string> hash, bool keepReal)
    {
        var remote = Text(e, "remote");
        var forwarded = Text(e, "forwardedFor");
        if (Parse(remote) is { } ip)
        {
            e["network"] = ClassOf(ip);
            if (IPAddress.IsLoopback(ip) && !string.IsNullOrWhiteSpace(forwarded))
            {
                e["viaProxy"] = true;
            }
        }

        if (keepReal)
        {
            return;
        }

        if (Parse(remote) is { } r)
        {
            e["remote"] = SafeHash(r, hash);
        }

        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            var parts = forwarded.Split(',').Select(p => p.Trim()).Select(p => Parse(p) is { } a ? SafeHash(a, hash) : p);
            e["forwardedFor"] = string.Join(", ", parts);
        }
    }

    /// <summary>The server's keyed hash (Campground.Shared keeps the key, per server).</summary>
    public static string ServerHash(IPAddress address) => IpHasher.Hash(address);

    /// <summary>True once the shared key folder is known, so <see cref="ServerHash"/> can work.</summary>
    public static bool Ready => CampgroundPaths.IsInitialized;

    /// <summary>loopback, private (home ranges, CGNAT and VPN) or public.</summary>
    public static string ClassOf(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return "loopback";
        }

        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            var isPrivate = b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254);
            return isPrivate ? "private" : "public";
        }

        // fc00::/7 unique local, fe80::/10 link local.
        return (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) ? "private" : "public";
    }

    private static string SafeHash(IPAddress ip, Func<IPAddress, string> hash)
    {
        try
        {
            return hash(ip);
        }
        catch (Exception)
        {
            return Unhashable;
        }
    }

    // Accepts "1.2.3.4", "[::1]:5000" and "1.2.3.4:5000" (a session's RemoteEndPoint may carry a port).
    private static IPAddress? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim();
        if (IPAddress.TryParse(v, out var ip))
        {
            return ip;
        }

        return IPEndPoint.TryParse(v, out var ep) ? ep.Address : null;
    }

    private static string? Text(JsonObject e, string key) => e[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
