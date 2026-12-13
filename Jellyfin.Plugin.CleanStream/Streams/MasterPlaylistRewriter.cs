using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Probe;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CleanStream.Streams;

/// <summary>
/// Adds <see cref="Ladder"/> quality steps to Jellyfin's master playlist (<c>GET /videos/{id}/master.m3u8</c>) for a
/// managed user whose player can switch between them. Everyone else, and every error, gets Jellyfin's playlist as it
/// was written.
/// </summary>
public sealed class MasterPlaylistRewriter
{
    private static readonly Regex MasterPath = new(@"^/videos/[^/]+/master\.m3u8$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Jellyfin's master playlists are a few KB; anything bigger is passed on without a look.
    private const int MaxBytes = 256 * 1024;

    private readonly Action<string, JsonObject> _write;
    private readonly Func<PluginConfiguration?> _config;
    private readonly Func<Guid, CancellationToken, Task<bool>> _isManaged;
    private readonly Func<EncodingOptions?> _encoding;
    private readonly ILogger? _logger;

    public MasterPlaylistRewriter(
        Action<string, JsonObject> write,
        Func<PluginConfiguration?> config,
        Func<Guid, CancellationToken, Task<bool>> isManaged,
        Func<EncodingOptions?> encoding,
        ILogger? logger = null)
    {
        _write = write;
        _config = config;
        _isManaged = isManaged;
        _encoding = encoding;
        _logger = logger;
    }

    public async Task Invoke(HttpContext context, Func<Task> next)
    {
        var config = _config();
        if (config is null
            || config.Mode == CleanStreamMode.Off
            || !config.Ladder
            || !HttpMethods.IsGet(context.Request.Method)
            || !MasterPath.IsMatch(context.Request.Path.Value ?? string.Empty)
            || !Ladder.ClientFits(context.Request.Headers.UserAgent.ToString()))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        byte[]? rewritten = null;
        try
        {
            rewritten = await RewriteAsync(context, config, bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "CleanStream: quality steps skipped");
        }

        var output = rewritten ?? bytes;
        if (!context.Response.HasStarted)
        {
            context.Response.ContentLength = output.Length;
        }

        await original.WriteAsync(output, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task<byte[]?> RewriteAsync(HttpContext context, PluginConfiguration config, byte[] bytes)
    {
        if (context.Response.StatusCode != StatusCodes.Status200OK || bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(bytes);
        if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            return null;
        }

        var userId = Campground.Shared.Security.AccessChecks.UserId(context.User) ?? Guid.Empty;
        var managed = await WithinBudget(_isManaged(userId, context.RequestAborted)).ConfigureAwait(false);
        var action = Ladder.Decide(config.Mode, managed, config.Ladder);
        if (action == StreamAction.Off)
        {
            return null;
        }

        var enc = _encoding();
        var hevc = enc?.AllowHevcEncoding ?? false;
        var tonemap = enc?.EnableTonemapping ?? false;
        var plan = Ladder.Plan(text, hevc, tonemap);
        var e = new JsonObject
        {
            ["playSessionId"] = context.Request.Query["PlaySessionId"].ToString(),
            ["userId"] = userId.ToString("N"),
            ["mediaSourceId"] = context.Request.Query["MediaSourceId"].ToString(),
            ["change"] = "ladder",
            ["action"] = action == StreamAction.Apply ? "apply" : "watch",
        };
        if (plan is null)
        {
            e["skipped"] = Ladder.WhyNot(text, hevc, tonemap) ?? "nothing to add";
        }
        else
        {
            e["mainMbps"] = Math.Round(plan.MainBandwidth / 1e6, 1);
            e["codec"] = plan.Codec;
            e["segmentSec"] = Ladder.SegmentSeconds;
            e["rungsMbps"] = new JsonArray(plan.Rungs.Select(r => (JsonNode?)JsonValue.Create(Math.Round(r.Bps / 1e6, 1))).ToArray());
        }

        _write("stream", e);
        return action == StreamAction.Apply && plan is not null ? Encoding.UTF8.GetBytes(plan.Playlist) : null;
    }

    private static async Task<bool> WithinBudget(Task<bool> check)
    {
        var done = await Task.WhenAny(check, Task.Delay(TranscodeManagerWrapper.ManagedCheckBudget)).ConfigureAwait(false);
        return done == check && check.IsCompletedSuccessfully && check.Result;
    }
}

/// <summary>Puts <see cref="MasterPlaylistRewriter"/> at the front of Jellyfin's pipeline.</summary>
public sealed class MasterPlaylistStartupFilter : IStartupFilter
{
    private readonly MasterPlaylistRewriter _rewriter;

    public MasterPlaylistStartupFilter(ProbeLog log, IServerConfigurationManager serverConfig, ILogger<MasterPlaylistRewriter> logger)
    {
        _rewriter = new MasterPlaylistRewriter(
            log.Write,
            () => Plugin.Instance?.Configuration,
            (id, ct) => UserScope.IsManagedAsync(id, ct),
            () => serverConfig.GetConfiguration<EncodingOptions>("encoding"),
            logger);
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(_rewriter.Invoke);
        next(app);
    };
}
