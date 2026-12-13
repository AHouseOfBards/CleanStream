using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.CleanStream.Configuration;

/// <summary>What CleanStream is allowed to do.</summary>
public enum CleanStreamMode
{
    /// <summary>Does nothing at all.</summary>
    Off,

    /// <summary>Observes and records what it sees (later: what it would have done). Never changes playback.</summary>
    WatchOnly,

    /// <summary>Acts on playback, for the managed users only.</summary>
    On
}

public class PluginConfiguration : BasePluginConfiguration
{
    public CleanStreamMode Mode { get; set; } = CleanStreamMode.WatchOnly;

    // What the probe records (each can be switched off on the dashboard).
    public bool RecordPlaybackInfo { get; set; } = true;

    public bool RecordPlaybackReports { get; set; } = true;

    public bool RecordVideoDelivery { get; set; } = true;

    /// <summary>Poster/artwork downloads: frequent while browsing, used to test speed estimates before play.</summary>
    public bool RecordImages { get; set; } = true;

    /// <summary>Full device profile each app sends with PlaybackInfo (large; log file only).</summary>
    public bool RecordDeviceProfiles { get; set; } = true;

    /// <summary>
    /// Keep viewers' real IP addresses in the log, for troubleshooting. Off: each address is stored as a keyed hash
    /// that only matches on this server (decision G6).
    /// </summary>
    public bool StoreRealAddresses { get; set; }

    /// <summary>
    /// "Only manage these users": Jellyfin user ids (any format Guid.Parse reads). Empty manages nobody. A beta gate:
    /// the released plugin has none. A Bonfire profile follows its main account. Watching and incident capture cover
    /// everyone; anything that changes playback covers only these users.
    /// </summary>
    public string[] ManagedUserIds { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Steadier web playback: lets the web player buffer up to 30 s ahead, sized by bitrate, where Jellyfin allows 6 s
    /// at high bitrates. Managed users only; Watch only reports what it would set.
    /// </summary>
    public bool WebBuffer { get; set; } = true;

    /// <summary>
    /// Quicker starts: FFmpeg looks at 5 s of the file before streaming, where Jellyfin lets it read up to 200 s or
    /// 1 GB. Jellyfin already knows the streams from its library scan. Managed users only; Watch only reports it.
    /// </summary>
    public bool FastStart { get; set; } = true;

    /// <summary>
    /// Quality steps: the browser and Android TV players can step down to a lower bitrate when the connection can't
    /// keep up, and back up when it can. The original stays first. Also cuts the original into 3 s segments.
    /// Managed users only; Watch only reports it.
    /// </summary>
    public bool Ladder { get; set; } = true;

    /// <summary>Find stalls, failed starts, restarts, errors and slow reads, with their likely cause.</summary>
    public bool CaptureIncidents { get; set; } = true;

    /// <summary>Days of probe log files to keep in the plugin's data folder.</summary>
    public int ProbeLogDays { get; set; } = 14;

    /// <summary>Recent events kept in memory for the dashboard.</summary>
    public int MemoryEvents { get; set; } = 3000;
}
