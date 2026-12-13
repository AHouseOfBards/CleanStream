using System.Text.Json.Nodes;
using Campground.Shared.Setup;
using Jellyfin.Plugin.CleanStream.Configuration;
using Jellyfin.Plugin.CleanStream.Diagnosis;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>CleanStream's own setup checks, given the facts.</summary>
public class SetupAdvisorTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_drive_with_repeated_slow_reads_is_called_out_with_its_libraries()
    {
        var incidents = Enumerable.Range(0, 3).Select(i => Incident("E:", "storage", Now.AddHours(-i), "Movies 1"))
            .Append(Incident("D:", "storage", Now.AddHours(-1), "Movies 2"))
            .Append(Incident("D:", "network", Now.AddHours(-1), "Movies 2"))
            .ToList();
        var c = SetupAdvisor.DriveTrouble(incidents, Now);
        Assert.Equal(CheckLevel.Warning, c.Level);
        Assert.Contains("E:", c.Title);
        Assert.Contains("3 times", c.Detail);
        Assert.Contains("Movies 1", c.Detail);
        Assert.DoesNotContain("D:", c.Detail);
    }

    [Fact]
    public void Slow_reads_older_than_a_day_or_from_other_causes_dont_count()
    {
        var incidents = Enumerable.Range(0, 3).Select(i => Incident("E:", "storage", Now.AddDays(-2), null))
            .Concat(Enumerable.Range(0, 3).Select(i => Incident("E:", "transcoder", Now, null)));
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.DriveTrouble(incidents, Now).Level);
    }

    [Fact]
    public void Proxy_traffic_without_known_proxies_is_a_problem()
    {
        Assert.Equal(CheckLevel.Problem, SetupAdvisor.ProxyTraffic(true, 0).Level);
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.ProxyTraffic(true, 1).Level);
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.ProxyTraffic(false, 0).Level);
    }

    // A real server (2026-12-12) had BetterPlay 0.1.0.0 still active next to CleanStream 0.4.1.0: the settings page
    // saved into BetterPlay, so Mode and the ticked users never reached CleanStream.
    [Fact]
    public void An_old_copy_still_active_is_a_problem_that_names_it()
    {
        var c = SetupAdvisor.OldCopies(new[] { ("BetterPlay", "0.1.0.0", true), ("BetterPlay", "0.2.0.0", false) });
        Assert.Equal(CheckLevel.Problem, c.Level);
        Assert.Contains("BetterPlay 0.1.0.0", c.Detail);
        Assert.DoesNotContain("0.2.0.0", c.Detail);
    }

    [Fact]
    public void Old_copies_that_are_superseded_or_absent_are_fine()
    {
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.OldCopies(new[] { ("BetterPlay", "0.2.0.0", false) }).Level);
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.OldCopies(Array.Empty<(string, string, bool)>()).Level);
    }

    [Fact]
    public void Typos_in_the_managed_users_are_reported()
    {
        var configured = new[] { "8615867e36174ad38d62639b3bdc1305", "Bard" };
        var c = SetupAdvisor.ManagedUsers(CleanStreamMode.WatchOnly, configured, UserScope.Parse(configured), _ => "Bard");
        Assert.Equal(CheckLevel.Warning, c.Level);
        Assert.Contains("1 of the 2", c.Detail);
    }

    [Fact]
    public void Managing_everyone_while_on_is_a_warning_but_not_while_watching()
    {
        Assert.Equal(CheckLevel.Warning, SetupAdvisor.ManagedUsers(CleanStreamMode.On, Array.Empty<string>(), null, _ => null).Level);
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.ManagedUsers(CleanStreamMode.WatchOnly, Array.Empty<string>(), null, _ => null).Level);
    }

    [Fact]
    public void The_managed_users_are_named()
    {
        var id = Guid.NewGuid();
        var c = SetupAdvisor.ManagedUsers(CleanStreamMode.WatchOnly, new[] { id.ToString("N") }, new HashSet<Guid> { id }, g => g == id ? "Bard" : null);
        Assert.Contains("Bard", c.Detail);
        Assert.Contains("1 user", c.Title);
    }

    [Fact]
    public void Recording_turned_off_says_which()
    {
        var c = SetupAdvisor.Recording(true, false, false);
        Assert.Equal(CheckLevel.Warning, c.Level);
        Assert.Contains("playback reports", c.Detail);
        Assert.Contains("video delivery", c.Detail);
        Assert.Equal(CheckLevel.Ok, SetupAdvisor.Recording(true, true, true).Level);
    }

    [Fact]
    public void Known_plugins_are_listed_and_others_are_not()
    {
        var checks = SetupAdvisor.OtherPlugins(new[] { "Intro Skipper", "Transcode Killer", "Bonfire", "Playback Reporting" }).ToList();
        Assert.Equal(3, checks.Count);
        Assert.Contains(checks, c => c.Title.StartsWith("Intro Skipper", StringComparison.Ordinal) && c.Detail.Contains("seek", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, c => c.Title.Contains("Bonfire", StringComparison.Ordinal));
    }

    [Fact]
    public void The_worst_comes_first()
    {
        var json = SetupAdvisor.ToJson(new[]
        {
            new SetupCheck("b", CheckLevel.Ok, "fine", "x"),
            new SetupCheck("a", CheckLevel.Problem, "bad", "y"),
            new SetupCheck("c", CheckLevel.Warning, "meh", "z"),
        });
        Assert.Equal(new[] { "problem", "warning", "ok" }, json.Select(j => j!["level"]!.GetValue<string>()));
    }

    private static JsonObject Incident(string drive, string cause, DateTime at, string? library) => new()
    {
        ["drive"] = drive, ["cause"] = cause, ["at"] = at.ToString("O"), ["library"] = library,
    };
}
