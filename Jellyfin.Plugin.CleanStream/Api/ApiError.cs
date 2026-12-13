using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CleanStream.Api;

/// <summary>
/// Errors as methodology/api.md A3 sets them: the status, a plain-text body for the person, and a snake_case code in
/// <c>X-Campground-Error</c> that callers branch on and that never changes once released. Coordination #68 moves this
/// into Campground.Shared; until it lands, this is the one place CleanStream writes the header.
/// </summary>
public static class ApiError
{
    public const string Header = "X-Campground-Error";

    public const string LogNameInvalid = "log_name_invalid";
    public const string LogNotFound = "log_not_found";
    public const string IncidentNotFound = "incident_not_found";
    public const string ReportInvalid = "report_invalid";

    /// <summary>Every code CleanStream can send. docs/api.md lists the same set; a test matches them pairwise.</summary>
    public static readonly IReadOnlyList<string> All = new[] { LogNameInvalid, LogNotFound, IncidentNotFound, ReportInvalid };

    public static ContentResult Send(ControllerBase controller, int status, string code, string message)
    {
        controller.Response.Headers[Header] = code;
        return new ContentResult { StatusCode = status, Content = message, ContentType = "text/plain; charset=utf-8" };
    }
}
