using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>
/// Jellyfin's transcode manager with CleanStream in front of <see cref="StartFfMpeg"/>. Every other call goes straight
/// through. For a managed user it shortens FFmpeg's look at the file (<see cref="FastStart"/>); for everyone else, and
/// on any error, Jellyfin gets its own command back unchanged.
/// </summary>
/// <remarks>
/// Why a wrapper and not CleanStream's own FFmpeg: Jellyfin's command already handles hardware encoding, tone mapping,
/// subtitles and Dolby Vision for this server. Rebuilding that would mean copying thousands of lines of EncodingHelper
/// and falling behind every 12.x release; the only part that makes big files slow to start is one input option.
/// </remarks>
public sealed class TranscodeManagerWrapper : ITranscodeManager, IDisposable
{
    /// <summary>How long the managed-user check may take before the stream starts as stock Jellyfin.</summary>
    public static readonly TimeSpan ManagedCheckBudget = TimeSpan.FromMilliseconds(500);

    // Media sources whose short start failed once: they start the stock way until Jellyfin restarts.
    private readonly ConcurrentDictionary<string, DateTime> _failedSources = new(StringComparer.OrdinalIgnoreCase);

    private readonly ITranscodeManager _inner;
    private readonly Action<string, JsonObject> _write;
    private readonly Func<PluginConfiguration?> _config;
    private readonly Func<Guid, CancellationToken, Task<bool>> _isManaged;
    private readonly ILogger? _logger;

    public TranscodeManagerWrapper(
        ITranscodeManager inner,
        Action<string, JsonObject> write,
        Func<PluginConfiguration?> config,
        Func<Guid, CancellationToken, Task<bool>> isManaged,
        ILogger? logger = null)
    {
        _inner = inner;
        _write = write;
        _config = config;
        _isManaged = isManaged;
        _logger = logger;
    }

    /// <summary>The wrapped manager, for the setup check.</summary>
    public ITranscodeManager Inner => _inner;

    /// <summary>Media sources that start the stock way after a failed short start.</summary>
    public IReadOnlyCollection<string> FailedSources => _failedSources.Keys.ToList();

    public async Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null)
    {
        await StopOtherStepsAsync(state).ConfigureAwait(false);

        string? shortArgs = null;
        try
        {
            shortArgs = await PlanAsync(state, commandLineArguments, userId, cancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "CleanStream: fast start skipped");
        }

        if (shortArgs is null)
        {
            return await _inner.StartFfMpeg(state, outputPath, commandLineArguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory).ConfigureAwait(false);
        }

        try
        {
            return await _inner.StartFfMpeg(state, outputPath, shortArgs, userId, transcodingJobType, cancellationTokenSource, workingDirectory).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // FFmpeg stopped before writing anything with the short look. Jellyfin's own command gets one go straight
            // away, and this file starts the stock way from now on. The failed job is removed first, or Jellyfin would
            // find it for this output path and serve from a process that has already exited.
            var source = state.MediaSource?.Id;
            if (!string.IsNullOrEmpty(source))
            {
                _failedSources[source] = DateTime.UtcNow;
            }

            _logger?.LogWarning("CleanStream: the short start failed ({Error}); starting the stock way", ex.Message);
            Record(state, userId, StreamAction.Apply, "probe", null, null, "failed, retried the stock way");
            var deviceId = state.Request?.DeviceId;
            if (!string.IsNullOrEmpty(deviceId))
            {
                await _inner.KillTranscodingJobs(deviceId, state.Request?.PlaySessionId, _ => false).ConfigureAwait(false);
            }

            return await _inner.StartFfMpeg(state, outputPath, commandLineArguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory).ConfigureAwait(false);
        }
    }

    /// <summary>The shortened command, or null to start Jellyfin's own.</summary>
    internal async Task<string?> PlanAsync(StreamState state, string args, Guid userId, CancellationToken ct)
    {
        var config = _config();
        if (config is null || config.Mode == CleanStreamMode.Off || !state.IsInputVideo)
        {
            return null;
        }

        var managed = await WithinBudget(_isManaged(userId, ct)).ConfigureAwait(false);
        var action = FastStart.Decide(config.Mode, managed, config.FastStart);
        if (action == StreamAction.Off)
        {
            return null;
        }

        var why = FastStart.WhyNot(state);
        if (why is null && state.MediaSource?.Id is { Length: > 0 } id && _failedSources.ContainsKey(id))
        {
            why = "failed here before";
        }

        var rewrite = why is null ? FastStart.Rewrite(args, FastStart.ProbeSeconds) : null;
        if (why is null && rewrite is null)
        {
            why = "already short";
        }

        Record(state, userId, action, "probe", rewrite?.FromSec, rewrite is null ? null : FastStart.ProbeSeconds, why);
        return action == StreamAction.Apply ? rewrite?.Args : null;
    }

    private void Record(StreamState state, Guid userId, StreamAction action, string change, double? fromSec, double? toSec, string? skipped)
    {
        try
        {
            var e = new JsonObject
            {
                ["playSessionId"] = state.Request?.PlaySessionId,
                ["userId"] = userId.ToString("N"),
                ["mediaSourceId"] = state.MediaSource?.Id,
                ["change"] = change,
                ["action"] = action == StreamAction.Apply ? "apply" : "watch",
            };
            if (fromSec is not null)
            {
                e["probeSecFrom"] = fromSec;
                e["probeSecTo"] = toSec;
            }

            if (skipped is not null)
            {
                e["skipped"] = skipped;
            }

            _write("stream", e);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "CleanStream: could not record a stream change");
        }
    }

    private static async Task<bool> WithinBudget(Task<bool> check)
    {
        var done = await Task.WhenAny(check, Task.Delay(ManagedCheckBudget)).ConfigureAwait(false);
        return done == check && check.IsCompletedSuccessfully && check.Result;
    }

    // ---- quality steps (Ladder) ----
    // Each step plays under its own play session id (base + "-cs" + kbps), because Jellyfin names a stream's files
    // after the play session (StreamingHelpers.GetOutputFilePath): sharing one id would mix two encodes' segments. So
    // Jellyfin sees separate jobs, and these keep it to one FFmpeg per viewer, as stock.

    // Base play session -> the ids seen for it (the base itself and each step that started), with when.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTime>> _steps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The play session ids known for this one's family, other than itself.</summary>
    public IReadOnlyList<string> OtherSteps(string playSessionId)
    {
        var key = Ladder.IsRung(playSessionId, out var b, out _) ? b : playSessionId;
        return _steps.TryGetValue(key, out var family)
            ? family.Keys.Where(k => !string.Equals(k, playSessionId, StringComparison.OrdinalIgnoreCase)).ToList()
            : Array.Empty<string>();
    }

    private async Task StopOtherStepsAsync(StreamState state)
    {
        try
        {
            var psid = state.Request?.PlaySessionId;
            var deviceId = state.Request?.DeviceId;
            if (string.IsNullOrEmpty(psid) || string.IsNullOrEmpty(deviceId))
            {
                return;
            }

            ConcurrentDictionary<string, DateTime> family;
            if (Ladder.IsRung(psid, out var baseSession, out _))
            {
                Prune();
                family = _steps.GetOrAdd(baseSession, _ => new(StringComparer.OrdinalIgnoreCase));
                family.TryAdd(baseSession, DateTime.UtcNow);
            }
            else if (!_steps.TryGetValue(psid, out family!))
            {
                return;
            }

            family[psid] = DateTime.UtcNow;
            foreach (var other in family.Keys.Where(k => !string.Equals(k, psid, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                await _inner.KillTranscodingJobs(deviceId, other, _ => true).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "CleanStream: could not stop another quality step");
        }
    }

    private void Prune()
    {
        if (_steps.Count < 200)
        {
            return;
        }

        var old = DateTime.UtcNow.AddHours(-12);
        foreach (var (key, family) in _steps)
        {
            if (family.Values.All(t => t < old))
            {
                _steps.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Pings every step of a play session. Jellyfin's own progress handler pings only the id the app reports (the
    /// base), from inside its manager, so a step's job would otherwise die 60 s into a pause.
    /// </summary>
    public void PingSteps(string? playSessionId, bool? isUserPaused)
    {
        if (string.IsNullOrEmpty(playSessionId))
        {
            return;
        }

        foreach (var other in OtherSteps(playSessionId))
        {
            try
            {
                _inner.PingTranscodingJob(other, isUserPaused);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "CleanStream: could not ping a quality step");
            }
        }
    }

    public TranscodingJob? GetTranscodingJob(string playSessionId) => _inner.GetTranscodingJob(playSessionId);

    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => _inner.GetTranscodingJob(path, type);

    public void PingTranscodingJob(string playSessionId, bool? isUserPaused)
    {
        _inner.PingTranscodingJob(playSessionId, isUserPaused);
        PingSteps(playSessionId, isUserPaused);
    }

    public async Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
    {
        await _inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles).ConfigureAwait(false);

        // Stopping the play session the app knows (playback stopped, or Jellyfin restarting the base stream) stops
        // its steps too. A step stopping on its own leaves the others alone.
        if (string.IsNullOrEmpty(playSessionId) || Ladder.IsRung(playSessionId, out _, out _))
        {
            return;
        }

        foreach (var other in OtherSteps(playSessionId))
        {
            try
            {
                await _inner.KillTranscodingJobs(deviceId, other, deleteFiles).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "CleanStream: could not stop a quality step");
            }
        }
    }

    public void ReportTranscodingProgress(TranscodingJob job, StreamState state, TimeSpan? transcodingPosition, float? framerate, double? percentComplete, long? bytesTranscoded, int? bitRate)
        => _inner.ReportTranscodingProgress(job, state, transcodingPosition, framerate, percentComplete, bytesTranscoded, bitRate);

    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => _inner.OnTranscodeBeginRequest(path, type);

    public void OnTranscodeEndRequest(TranscodingJob job) => _inner.OnTranscodeEndRequest(job);

    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) => _inner.LockAsync(outputPath, cancellationToken);

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
