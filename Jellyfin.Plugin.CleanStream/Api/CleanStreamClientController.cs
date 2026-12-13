using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Campground.Shared.Security;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Probe;
using Jellyfin.Plugin.CleanStream.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CleanStream.Api;

/// <summary>
/// The routes the injected web script (cleanstream.js) calls, as the signed-in viewer, not an administrator. Each one
/// answers for the caller only.
/// </summary>
[ApiController]
[Route("CleanStream")]
[Authorize]
public class CleanStreamClientController : ControllerBase
{
    /// <summary>How often the script sends a report while something plays.</summary>
    public const int ReportSeconds = 10;

    // A report sooner than this after the last one for the same play session is dropped: the script sends one every
    // ReportSeconds, so anything faster is a loop or a second tab, and the log mustn't grow with it.
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(3);
    private static readonly ConcurrentDictionary<string, DateTime> LastReport = new(StringComparer.Ordinal);

    private readonly ProbeLog _log;

    public CleanStreamClientController(ProbeLog log)
    {
        _log = log;
    }

    /// <summary>What the script should do for this viewer on this kind of app.</summary>
    [HttpGet("client/config")]
    public async Task<ActionResult<JsonObject>> Config()
    {
        var c = Plugin.Instance?.Configuration;
        var action = BufferAction.Off;
        var ladder = Streams.StreamAction.Off;
        if (c is not null && AccessChecks.UserId(User) is { } userId)
        {
            var managed = await UserScope.IsManagedAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
            action = WebPlayer.Decide(c.Mode, managed, c.WebBuffer);
            ladder = Streams.Ladder.Decide(c.Mode, managed, c.Ladder);
        }

        return new JsonObject
        {
            ["action"] = action.ToString().ToLowerInvariant(),
            // Quality steps in this viewer's playlists: the script starts hls.js on the original, not the lowest step.
            ["ladder"] = ladder.ToString().ToLowerInvariant(),
            ["maxBufferSec"] = WebPlayer.MaxBufferSec,
            ["reportSec"] = ReportSeconds,
        };
    }

    /// <summary>A report from the web player: buffer, bandwidth, errors. Recorded as a "player" event.</summary>
    [HttpPost("client/report")]
    [RequestSizeLimit(8192)]
    public ActionResult Report([FromBody] JsonNode? body)
    {
        var report = WebPlayer.Sanitize(body);
        if (report is null)
        {
            return ApiError.Send(this, 400, ApiError.ReportInvalid, "That report has no valid play session.");
        }

        var userId = AccessChecks.UserId(User);
        var key = userId + "|" + report["playSessionId"]!.GetValue<string>();
        var now = DateTime.UtcNow;
        if (LastReport.TryGetValue(key, out var last) && now - last < MinGap)
        {
            return NoContent();
        }

        LastReport[key] = now;
        if (LastReport.Count > 2000)
        {
            foreach (var old in LastReport.Where(p => now - p.Value > TimeSpan.FromMinutes(5)).Select(p => p.Key).ToList())
            {
                LastReport.TryRemove(old, out _);
            }
        }

        report["userId"] = userId?.ToString("N");
        _log.Write("player", report);
        return NoContent();
    }

    /// <summary>
    /// Anonymous: the script itself. A script tag sends no token, and the file holds no settings or user data; it
    /// asks <c>client/config</c> as the viewer before it does anything.
    /// </summary>
    [HttpGet("web/cleanstream.js")]
    [AllowAnonymous]
    public ActionResult Script()
    {
        Response.Headers.CacheControl = "public, max-age=86400";
        return Content(WebScript.Read(), "application/javascript; charset=utf-8");
    }
}
