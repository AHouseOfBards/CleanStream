using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Campground.Shared.Setup;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using Jellyfin.Plugin.CleanStream.Probe;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CleanStream.Api;

/// <summary>
/// CleanStream's API (docs/api.md). Fails closed: every route is admin unless it opts out with [AllowAnonymous].
/// </summary>
[ApiController]
[Route("CleanStream")]
[Authorize(Policy = Policies.RequiresElevation)]
public class CleanStreamController : ControllerBase
{
    /// <summary>Goes up only for a break (methodology/api.md A6).</summary>
    public const int ApiVersion = 1;

    private static readonly Regex LogName = new(@"^\d{4}-\d{2}-\d{2}\.jsonl$", RegexOptions.Compiled);
    private readonly ProbeLog _log;
    private readonly IncidentService _incidents;
    private readonly IServerConfigurationManager _config;
    private readonly IUserManager _users;
    private readonly IPluginManager _plugins;

    public CleanStreamController(ProbeLog log, IncidentService incidents, IServerConfigurationManager config, IUserManager users, IPluginManager plugins)
    {
        _log = log;
        _incidents = incidents;
        _config = config;
        _users = users;
        _plugins = plugins;
    }

    /// <summary>Anonymous: the API version and feature flags, nothing about the server's users or settings.</summary>
    [HttpGet("info")]
    [AllowAnonymous]
    public ActionResult<JsonObject> Info() => new JsonObject { ["apiVersion"] = ApiVersion, ["features"] = new JsonArray() };

    /// <summary>Version, mode, what's recorded, which hooks have fired (and when), and server settings that matter.</summary>
    [HttpGet("status")]
    public ActionResult<JsonObject> Status()
    {
        var hooks = new JsonObject();
        foreach (var (name, stat) in _log.Stats.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            hooks[name] = new JsonObject { ["count"] = stat.Count, ["last"] = stat.Last?.ToString("O") };
        }

        var cfg = ProbeLog.Config;
        return new JsonObject
        {
            ["version"] = typeof(Plugin).Assembly.GetName().Version?.ToString(),
            ["mode"] = cfg?.Mode.ToString(),
            ["recording"] = new JsonObject
            {
                ["playbackInfo"] = cfg?.RecordPlaybackInfo,
                ["playbackReports"] = cfg?.RecordPlaybackReports,
                ["videoDelivery"] = cfg?.RecordVideoDelivery,
                ["images"] = cfg?.RecordImages,
                ["deviceProfiles"] = cfg?.RecordDeviceProfiles,
                ["incidents"] = cfg?.CaptureIncidents,
                ["realAddresses"] = cfg?.StoreRealAddresses,
            },
            ["hooks"] = hooks,
            ["droppedEvents"] = _log.Dropped,
            ["incidents"] = _incidents.All.Count,
            ["server"] = ServerSnapshot(),
            ["serverTime"] = DateTime.UtcNow.ToString("O"),
        };
    }

    /// <summary>Recent events, oldest first. kind: playbackinfo | start | progress | stop | delivery | image | incident.</summary>
    [HttpGet("events")]
    public ActionResult<JsonArray> Events([FromQuery] int minutes = 30, [FromQuery] string? kind = null, [FromQuery] int limit = 500)
    {
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(minutes, 1, 10080));
        var arr = new JsonArray();
        foreach (var e in _log.Recent(since, string.IsNullOrWhiteSpace(kind) ? null : kind).TakeLast(Math.Clamp(limit, 1, 5000)))
        {
            arr.Add(e.DeepClone());
        }

        return arr;
    }

    /// <summary>Forgets the events held in memory. The log files are kept.</summary>
    [HttpDelete("events")]
    public ActionResult ClearEvents()
    {
        _log.ClearMemory();
        return NoContent();
    }

    /// <summary>
    /// One line per play session: its health (Healthy / AtRisk / Stalled / Paused / Ended / Idle), buffer ahead, late
    /// and repeated requests, why it transcodes, its startup breakdown, and whether CleanStream manages its user.
    /// </summary>
    [HttpGet("sessions")]
    public async Task<ActionResult<JsonArray>> Sessions([FromQuery] int minutes = 180)
    {
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(minutes, 1, 10080));
        var list = SessionAnalyzer.Summarize(_log.Recent(since, null).ToList(), DateTime.UtcNow);
        foreach (var s in list.OfType<JsonObject>())
        {
            s["managed"] = Guid.TryParse(Ev.Str(s, "userId"), out var id) ? await UserScope.IsManagedAsync(id, HttpContext.RequestAborted).ConfigureAwait(false) : null;
        }

        return list;
    }

    /// <summary>Incidents, newest first, optionally only one cause or drive, within the last <paramref name="hours"/>.</summary>
    [HttpGet("incidents")]
    public ActionResult<JsonArray> Incidents([FromQuery] int hours = 168, [FromQuery] string? cause = null, [FromQuery] string? drive = null, [FromQuery] int limit = 200)
    {
        var since = DateTime.UtcNow.AddHours(-Math.Clamp(hours, 1, 24 * 365));
        var arr = new JsonArray();
        foreach (var i in _incidents.All
                     .Where(i => DateTime.TryParse(Ev.Str(i, "at"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) && t.ToUniversalTime() >= since)
                     .Where(i => string.IsNullOrEmpty(cause) || string.Equals(Ev.Str(i, "cause"), cause, StringComparison.OrdinalIgnoreCase))
                     .Where(i => string.IsNullOrEmpty(drive) || string.Equals(Ev.Str(i, "drive"), drive, StringComparison.OrdinalIgnoreCase))
                     .Take(Math.Clamp(limit, 1, 1000)))
        {
            arr.Add(i.DeepClone());
        }

        return arr;
    }

    /// <summary>One incident.</summary>
    [HttpGet("incidents/{id}")]
    public ActionResult<JsonObject> Incident([FromRoute] string id)
        => _incidents.Get(id) is { } i ? (JsonObject)i.DeepClone() : ApiError.Send(this, 404, ApiError.IncidentNotFound, "There's no incident with that id. It may have been removed with its user, or aged out.");

    /// <summary>One line per drive: sessions, time to first byte for copied video, incidents by cause, libraries.</summary>
    [HttpGet("drives")]
    public ActionResult<JsonArray> DriveSummary([FromQuery] int hours = 168)
    {
        var since = DateTime.UtcNow.AddHours(-Math.Clamp(hours, 1, 24 * 365));
        var sessions = PlaySession.Group(_log.Recent(since, null).Where(e => Ev.Str(e, "kind") is not ("image" or "incident")));
        var incidents = _incidents.All.Where(i => DateTime.TryParse(Ev.Str(i, "at"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) && t.ToUniversalTime() >= since);
        return Drives.Summary(sessions, incidents);
    }

    /// <summary>The setup check: the shared Campground checks and CleanStream's own, worst first.</summary>
    [HttpGet("setup-checks")]
    public ActionResult<JsonArray> SetupChecks()
    {
        var checks = new List<SetupCheck>();
        try
        {
            checks.AddRange(Campground.Shared.Setup.SetupChecks.RunAll(HttpContext, _config));
        }
        catch (Exception ex)
        {
            checks.Add(new SetupCheck("shared-checks", CheckLevel.Info, "Couldn't run the shared checks", ex.Message));
        }

        var cfg = ProbeLog.Config ?? new PluginConfiguration();
        checks.Add(SetupAdvisor.Mode(cfg.Mode));
        checks.Add(SetupAdvisor.Recording(cfg.RecordPlaybackInfo, cfg.RecordPlaybackReports, cfg.RecordVideoDelivery));
        checks.Add(SetupAdvisor.ManagedUsers(cfg.Mode, cfg.ManagedUserIds, UserScope.Parse(cfg.ManagedUserIds), id => _users.GetUserById(id)?.Username));
        checks.Add(SetupAdvisor.DriveTrouble(_incidents.All, DateTime.UtcNow));
        TryAdd(checks, () =>
        {
            var net = _config.GetNetworkConfiguration();
            var seen = _log.Stats.TryGetValue("forwarded-from-loopback", out var fwd) && fwd.Count > 0;
            return new[] { SetupAdvisor.ProxyTraffic(seen, net.KnownProxies.Length) };
        });
        TryAdd(checks, () =>
        {
            var enc = _config.GetEncodingOptions();
            return new[] { SetupAdvisor.Throttling(enc.EnableThrottling, enc.ThrottleDelaySeconds), SetupAdvisor.SegmentDeletion(enc.EnableSegmentDeletion, enc.SegmentKeepSeconds) };
        });
        TryAdd(checks, () => new[] { SetupAdvisor.RemoteLimit(_config.Configuration.RemoteClientBitrateLimit) });
        TryAdd(checks, () => SetupAdvisor.OtherPlugins(_plugins.Plugins.Select(p => p.Name)).ToArray());
        TryAdd(checks, () =>
        {
            var self = typeof(Plugin).Assembly.GetName().Version;
            var others = _plugins.Plugins
                .Where(p => p.Id == Plugin.Instance?.Id && !(p.Name == "CleanStream" && p.Version == self))
                .Select(p => (p.Name, p.Version.ToString(), p.Instance is not null && p.Manifest.Status is MediaBrowser.Model.Plugins.PluginStatus.Active));
            return new[] { SetupAdvisor.OldCopies(others) };
        });
        return SetupAdvisor.ToJson(checks);
    }

    /// <summary>The probe log files, newest first.</summary>
    [HttpGet("logs")]
    public ActionResult<JsonArray> Logs()
    {
        var files = new JsonArray();
        if (ProbeLog.Folder is { } folder && Directory.Exists(folder))
        {
            foreach (var f in new DirectoryInfo(folder).GetFiles("*.jsonl").OrderByDescending(f => f.Name, StringComparer.Ordinal))
            {
                files.Add(new JsonObject { ["name"] = f.Name, ["kb"] = f.Length / 1024 });
            }
        }

        return files;
    }

    /// <summary>Downloads one day's probe log file (yyyy-MM-dd.jsonl).</summary>
    [HttpGet("logs/{name}")]
    public ActionResult Log([FromRoute] string name)
    {
        if (!LogName.IsMatch(name))
        {
            return ApiError.Send(this, 400, ApiError.LogNameInvalid, "A log file name looks like 2026-12-12.jsonl.");
        }

        var path = ProbeLog.Folder is { } folder ? Path.Combine(folder, name) : null;
        if (path is null || !System.IO.File.Exists(path))
        {
            return ApiError.Send(this, 404, ApiError.LogNotFound, "There's no log file for that day.");
        }

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return File(stream, "application/x-ndjson", "cleanstream-" + name);
    }

    private static void TryAdd(List<SetupCheck> checks, Func<IEnumerable<SetupCheck?>> make)
    {
        try
        {
            checks.AddRange(make().OfType<SetupCheck>());
        }
        catch (Exception)
        {
            // A setting Jellyfin can't read is left out rather than failing the whole check.
        }
    }

    /// <summary>Server settings that change how playback behaves or how CleanStream reads it.</summary>
    private JsonObject ServerSnapshot()
    {
        var o = new JsonObject();
        try
        {
            var enc = _config.GetEncodingOptions();
            o["hardwareAcceleration"] = enc.HardwareAccelerationType.ToString();
            o["throttleTranscodes"] = enc.EnableThrottling;
            o["throttleDelaySeconds"] = enc.ThrottleDelaySeconds;
            o["deleteSegments"] = enc.EnableSegmentDeletion;
            o["segmentKeepSeconds"] = enc.SegmentKeepSeconds;
        }
        catch (Exception ex)
        {
            o["encodingError"] = ex.GetType().Name;
        }

        try
        {
            var net = _config.GetNetworkConfiguration();
            o["knownProxies"] = net.KnownProxies.Length;
        }
        catch (Exception ex)
        {
            o["networkError"] = ex.GetType().Name;
        }

        return o;
    }
}
