using System.Text.Json.Nodes;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CleanStream.Api;

/// <summary>
/// Deprecated: the probe releases' routes (BetterPlay 0.1–0.2), kept for this one release so nothing that still calls
/// them breaks on the upgrade. Removed after 0.3. Each one answers as its new route does.
/// </summary>
[ApiController]
[Route("BetterPlay")]
[Authorize(Policy = Policies.RequiresElevation)]
public class BetterPlayController : ControllerBase
{
    private readonly CleanStreamController _api;

    public BetterPlayController(CleanStreamController api)
    {
        _api = api;
    }

    [HttpGet("Status")]
    public ActionResult<JsonObject> Status() => With(c => c.Status());

    [HttpGet("Probe")]
    public ActionResult<JsonArray> Probe([FromQuery] int minutes = 30, [FromQuery] string? kind = null, [FromQuery] int limit = 500)
        => With(c => c.Events(minutes, kind, limit));

    [HttpGet("Sessions")]
    public Task<ActionResult<JsonArray>> Sessions([FromQuery] int minutes = 180) => With(c => c.Sessions(minutes));

    [HttpPost("Clear")]
    public ActionResult Clear() => With(c => c.ClearEvents());

    [HttpGet("Logs/{name}")]
    public ActionResult Log([FromRoute] string name) => With(c => c.Log(name));

    // The new controller answers with this request's context, so headers and the user are this request's.
    private T With<T>(Func<CleanStreamController, T> call)
    {
        _api.ControllerContext = ControllerContext;
        return call(_api);
    }
}
