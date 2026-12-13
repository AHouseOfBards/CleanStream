using Jellyfin.Plugin.CleanStream.Configuration;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>What CleanStream does to a stream Jellyfin is about to start.</summary>
public enum StreamAction
{
    /// <summary>Jellyfin's command, untouched, and nothing recorded.</summary>
    Off,

    /// <summary>Records what it would change (Watch only).</summary>
    Watch,

    /// <summary>Changes it.</summary>
    Apply
}

/// <summary>
/// The rules for starting a stream without Jellyfin's long look at the file. Stub: replaced in the next commit.
/// </summary>
public static class FastStart
{
    public const int ProbeSeconds = 5;

    public static StreamAction Decide(CleanStreamMode mode, bool managed, bool fastStart) => StreamAction.Off;

    public static string? WhyNot(EncodingJobInfo state) => "stub";

    public static (string Args, double FromSec)? Rewrite(string args, int seconds) => null;
}
