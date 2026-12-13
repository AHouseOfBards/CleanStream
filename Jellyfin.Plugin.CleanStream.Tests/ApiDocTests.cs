using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CleanStream.Api;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>
/// docs/api.md against the built assembly (methodology/api.md §C, until the shared check exists): every route is
/// documented with the level it enforces, every documented route exists, and the error codes match. Pairwise, and an
/// empty side fails.
/// </summary>
public class ApiDocTests
{
    private static readonly string Doc = File.ReadAllText(FindDoc());

    [Fact]
    public void Every_route_is_documented_with_the_level_it_enforces_and_nothing_else_is()
    {
        var built = BuiltRoutes();
        var documented = DocumentedRoutes();
        Assert.NotEmpty(built);
        Assert.NotEmpty(documented);

        var undocumented = built.Except(documented).ToList();
        var missing = documented.Except(built).ToList();
        Assert.True(undocumented.Count == 0, "Not in docs/api.md (or a different level there): " + string.Join("; ", undocumented));
        Assert.True(missing.Count == 0, "In docs/api.md but not built (or a different level): " + string.Join("; ", missing));
    }

    [Fact]
    public void Every_anonymous_route_is_in_the_anonymous_table_with_a_reason()
    {
        var anon = BuiltRoutes().Where(r => r.EndsWith(" anon", StringComparison.Ordinal)).Select(r => r[..^5]).ToList();
        Assert.NotEmpty(anon);
        var table = Section("Anonymous routes");
        foreach (var route in anon)
        {
            var row = table.Split('\n').FirstOrDefault(l => l.Contains(route, StringComparison.OrdinalIgnoreCase));
            Assert.True(row is not null, route + " isn't in the anonymous table");
            Assert.True(row!.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length >= 2, route + " has no reason");
        }
    }

    [Fact]
    public void The_error_codes_sent_are_the_ones_documented()
    {
        var documented = Regex.Matches(Section("Errors"), @"^\| `([a-z_]+)` \|", RegexOptions.Multiline).Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
        var sent = ApiError.All.OrderBy(x => x).ToList();
        Assert.NotEmpty(documented);
        Assert.Equal(sent, documented);

        // And each one is used by a route, not just declared.
        var source = string.Join('\n', Directory.GetFiles(Path.Combine(RepoRoot(), "Jellyfin.Plugin.CleanStream", "Api"), "*.cs").Select(File.ReadAllText));
        foreach (var field in typeof(ApiError).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.Name != nameof(ApiError.Header)))
        {
            Assert.Contains("ApiError." + field.Name + ",", source, StringComparison.Ordinal);
        }
    }

    // The probe releases' /BetterPlay/ routes were kept through 0.3 only (docs/api.md "Stability"). Every route lives
    // under /cleanstream/ from 0.4.
    [Fact]
    public void Every_route_is_under_cleanstream()
    {
        var built = BuiltRoutes();
        Assert.NotEmpty(built);
        var outside = built.Where(r => !r.Split(' ')[1].StartsWith("/cleanstream/", StringComparison.Ordinal)).ToList();
        Assert.True(outside.Count == 0, "Not under /cleanstream/: " + string.Join("; ", outside));
    }

    // "GET /cleanstream/status admin", one per action, from the controllers' attributes.
    private static HashSet<string> BuiltRoutes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in typeof(Plugin).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract))
        {
            var prefix = type.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            var classLevel = Level(type.GetCustomAttribute<AuthorizeAttribute>(), type.GetCustomAttribute<AllowAnonymousAttribute>());
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var http in method.GetCustomAttributes<HttpMethodAttribute>())
                {
                    var level = method.GetCustomAttribute<AllowAnonymousAttribute>() is not null ? "anon"
                        : Level(method.GetCustomAttribute<AuthorizeAttribute>(), null) is { } own && own != "none" ? own
                        : classLevel;
                    var path = ("/" + prefix + (string.IsNullOrEmpty(http.Template) ? string.Empty : "/" + http.Template)).ToLowerInvariant();
                    foreach (var verb in http.HttpMethods)
                    {
                        set.Add($"{verb} {path} {level}");
                    }
                }
            }
        }

        return set;
    }

    private static string Level(AuthorizeAttribute? authorize, AllowAnonymousAttribute? anonymous)
        => anonymous is not null ? "anon"
            : authorize is null ? "none"
            : authorize.Policy == Policies.RequiresElevation ? "admin"
            : string.IsNullOrEmpty(authorize.Policy) ? "user"
            : "policy:" + authorize.Policy;

    private static HashSet<string> DocumentedRoutes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(Section("All routes"), @"^\| (GET|POST|PUT|PATCH|DELETE) \| (\S+) \| (\w+) \|", RegexOptions.Multiline))
        {
            set.Add($"{m.Groups[1].Value} {m.Groups[2].Value.ToLowerInvariant()} {m.Groups[3].Value}");
        }

        return set;
    }

    private static string Section(string heading)
    {
        var start = Doc.IndexOf("## " + heading + "\n", StringComparison.Ordinal);
        if (start < 0)
        {
            start = Doc.IndexOf("## " + heading + "\r\n", StringComparison.Ordinal);
        }

        Assert.True(start >= 0, "docs/api.md has no \"## " + heading + "\" section");
        var next = Doc.IndexOf("\n## ", start + 3, StringComparison.Ordinal);
        return (next < 0 ? Doc[start..] : Doc[start..next]).Replace("\r", string.Empty);
    }

    private static string FindDoc() => Path.Combine(RepoRoot(), "docs", "api.md");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "api.md")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir is not null, "docs/api.md not found above " + AppContext.BaseDirectory);
        return dir!.FullName;
    }
}
