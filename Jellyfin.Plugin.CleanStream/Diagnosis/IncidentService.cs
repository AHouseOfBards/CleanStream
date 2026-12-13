using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CleanStream.Diagnosis;

/// <summary>
/// Runs the incident detector over recent events every 15 s, adds what only the server knows (the library, Jellyfin's
/// log around the moment, the FFmpeg log), and keeps each incident: in memory for the dashboard, and in the probe
/// log, so retention and a deleted user's removal cover it. Watch-only, never on a request's path.
/// </summary>
public sealed class IncidentService : IHostedService, IDisposable
{
    /// <summary>Incidents are kept this long after their moment, so the stop, restart and log around it are in.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private const int MemoryLimit = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(20);

    private readonly ProbeLog _log;
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<IncidentService> _logger;
    private readonly ConcurrentDictionary<string, JsonObject> _incidents = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private (DateTime Until, List<(string, IReadOnlyList<string>)> Folders) _libraries = (DateTime.MinValue, new());
    private Task? _loop;

    public IncidentService(ProbeLog log, ILibraryManager library, IApplicationPaths paths, ILogger<IncidentService> logger)
    {
        _log = log;
        _library = library;
        _paths = paths;
        _logger = logger;
        _log.UserRemoved += OnUserRemoved;
    }

    /// <summary>Kept incidents, newest first.</summary>
    public IReadOnlyList<JsonObject> All => _incidents.Values.OrderByDescending(i => Ev.Str(i, "at"), StringComparer.Ordinal).ToList();

    public JsonObject? Get(string id) => _incidents.TryGetValue(id, out var i) ? i : null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(LoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _log.UserRemoved -= OnUserRemoved;
        _stop.Cancel();
        _stop.Dispose();
    }

    /// <summary>One pass: find, add context, keep. Public for the dashboard's refresh and for tests.</summary>
    public int Scan(DateTime nowUtc)
    {
        if (!ProbeLog.Enabled || ProbeLog.Config?.CaptureIncidents == false)
        {
            return 0;
        }

        var events = _log.Recent(nowUtc - Lookback, null).Where(e => Ev.Str(e, "kind") is not ("image" or "incident")).ToList();
        var added = 0;
        foreach (var incident in IncidentDetector.Find(PlaySession.Group(events), nowUtc, Settle))
        {
            if (Ev.Str(incident, "id") is not { } id || _incidents.ContainsKey(id))
            {
                continue;
            }

            AddContext(incident);
            if (_incidents.TryAdd(id, incident))
            {
                added++;
                _log.Write("incident", (JsonObject)incident.DeepClone());
            }
        }

        Trim();
        return added;
    }

    private async Task LoopAsync()
    {
        LoadKept();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, _stop.Token).ConfigureAwait(false);
                Scan(DateTime.UtcNow);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "CleanStream: an incident scan failed");
            }
        }
    }

    private void AddContext(JsonObject incident)
    {
        try
        {
            incident["library"] = Drives.LibraryOf(Ev.Str(incident, "path"), Libraries());
            if (DateTime.TryParse(Ev.Str(incident, "at"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
            {
                incident["serverLog"] = ServerLogs.ErrorsNear(_paths.LogDirectoryPath, at.ToUniversalTime(), Settle);
                if (Ev.Str(incident, "playMethod") is not "DirectPlay")
                {
                    incident["ffmpegLog"] = ServerLogs.FfmpegLogFor(_paths.LogDirectoryPath, Ev.Str(incident, "mediaSourceId"), at.ToUniversalTime());
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CleanStream: couldn't add context to an incident");
        }
    }

    private List<(string, IReadOnlyList<string>)> Libraries()
    {
        if (_libraries.Until > DateTime.UtcNow)
        {
            return _libraries.Folders;
        }

        var folders = _library.GetVirtualFolders()
            .Select(v => (v.Name ?? string.Empty, (IReadOnlyList<string>)(v.Locations ?? Array.Empty<string>())))
            .ToList();
        _libraries = (DateTime.UtcNow.AddMinutes(10), folders);
        return folders;
    }

    // The incidents already in the log files, so a restart doesn't forget them or report them twice.
    private void LoadKept()
    {
        try
        {
            if (ProbeLog.Folder is not { } folder || !Directory.Exists(folder))
            {
                return;
            }

            foreach (var f in Directory.GetFiles(folder, "*.jsonl").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                foreach (var line in File.ReadLines(f))
                {
                    if (!line.Contains("\"kind\":\"incident\"", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        if (JsonNode.Parse(line) is JsonObject o && Ev.Str(o, "id") is { } id)
                        {
                            _incidents.TryAdd(id, o);
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }

                if (_incidents.Count >= MemoryLimit)
                {
                    break;
                }
            }

            Trim();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CleanStream: couldn't read kept incidents");
        }
    }

    private void Trim()
    {
        if (_incidents.Count <= MemoryLimit)
        {
            return;
        }

        foreach (var old in _incidents.Values.OrderBy(i => Ev.Str(i, "at"), StringComparer.Ordinal).Take(_incidents.Count - MemoryLimit).ToList())
        {
            if (Ev.Str(old, "id") is { } id)
            {
                _incidents.TryRemove(id, out _);
            }
        }
    }

    private void OnUserRemoved(Guid userId, string? userName, IReadOnlySet<string> sessions)
    {
        foreach (var (id, incident) in _incidents.ToList())
        {
            if (ProbeLogFiles.BelongsTo(incident, userId, userName, sessions))
            {
                _incidents.TryRemove(id, out _);
            }
        }
    }
}
