using Jellyfin.Plugin.CleanStream.Configuration;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>One quality step added under the original.</summary>
public sealed record Rung(int Bps, int Width, int Height, string PlaySessionId);

/// <summary>The rewritten master playlist and what was added.</summary>
public sealed record LadderPlan(string Playlist, IReadOnlyList<Rung> Rungs, int MainBandwidth, string Codec);

/// <summary>Quality steps in Jellyfin's master playlist. Stub: replaced in the next commit.</summary>
public static class Ladder
{
    public static readonly double[] RungMbps = { 40, 25, 16, 10, 6.5, 4, 2.5 };

    public const int SegmentSeconds = 3;

    public static StreamAction Decide(CleanStreamMode mode, bool managed, bool ladder) => StreamAction.Off;

    public static bool ClientFits(string? userAgent) => false;

    public static bool IsRung(string? playSessionId, out string baseSession, out int kbps)
    {
        baseSession = playSessionId ?? string.Empty;
        kbps = 0;
        return false;
    }

    public static string? WhyNot(string master, bool hevcEncoding, bool tonemapping) => "stub";

    public static LadderPlan? Plan(string master, bool hevcEncoding, bool tonemapping) => null;
}
