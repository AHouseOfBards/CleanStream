using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>
/// Passes each playback report's ping on to the play session's quality steps. Jellyfin's transcode manager handles
/// progress itself (TranscodeManager.OnPlaybackProgress, 12.0–12.4), so the wrapper never sees those pings.
/// </summary>
public sealed class StepPinger : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly ITranscodeManager _transcodes;

    public StepPinger(ISessionManager sessions, ITranscodeManager transcodes)
    {
        _sessions = sessions;
        _transcodes = transcodes;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStart += OnProgress;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStart -= OnProgress;
        return Task.CompletedTask;
    }

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (_transcodes is TranscodeManagerWrapper w)
        {
            w.PingSteps(e.PlaySessionId, e.IsPaused);
        }
    }
}
