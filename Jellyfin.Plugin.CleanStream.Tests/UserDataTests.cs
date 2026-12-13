using System.Text.Json.Nodes;
using Jellyfin.Plugin.CleanStream.Probe;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

// A deleted Jellyfin user must not stay in the probe log (Campground.Shared UserDataCleanup). Every test writes real
// log files in a temp folder and runs the real code against them.
public sealed class UserDataTests : IDisposable
{
    private static readonly Guid Gone = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Kept = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cleanstream-userdata-" + Guid.NewGuid().ToString("N"));

    public UserDataTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Line(Guid? id, string? name, string kind = "progress")
    {
        var o = new JsonObject { ["kind"] = kind, ["t"] = "2026-12-12T10:00:00.0000000Z" };
        if (id is { } g)
        {
            o["userId"] = g.ToString("N");
        }

        if (name is not null)
        {
            o["user"] = name;
        }

        return o.ToJsonString();
    }

    private void File(string name, params string[] lines) => System.IO.File.WriteAllLines(Path.Combine(_dir, name), lines);

    private string[] Read(string name) => System.IO.File.ReadAllLines(Path.Combine(_dir, name));

    [Fact]
    public void Removes_the_users_lines_by_id_from_every_day_and_keeps_the_rest()
    {
        File("2026-12-11.jsonl", Line(Gone, "alice"), Line(Kept, "bob"), Line(null, null, "image"));
        File("2026-12-12.jsonl", Line(Kept, "bob"), Line(Gone, "alice"), Line(Gone, "alice"));

        var removed = ProbeLogFiles.RemoveUser(_dir, Gone, null);

        Assert.Equal(3, removed);
        Assert.Equal(new[] { Line(Kept, "bob"), Line(null, null, "image") }, Read("2026-12-11.jsonl"));
        Assert.Equal(new[] { Line(Kept, "bob") }, Read("2026-12-12.jsonl"));
    }

    // Segment and PlaybackInfo lines carried no user before 0.3: they belong to the user through the play session,
    // and the session's start can sit in an earlier day's file than its segments.
    [Fact]
    public void Removes_the_sessions_segment_and_play_request_lines_that_carry_no_user()
    {
        var start = new JsonObject { ["kind"] = "start", ["userId"] = Gone.ToString("N"), ["playSessionId"] = "ps-gone" }.ToJsonString();
        var segment = new JsonObject { ["kind"] = "delivery", ["playSessionId"] = "ps-gone", ["segment"] = 3 }.ToJsonString();
        var request = new JsonObject { ["kind"] = "playbackinfo", ["response"] = new JsonObject { ["playSessionId"] = "ps-gone" } }.ToJsonString();
        var otherSegment = new JsonObject { ["kind"] = "delivery", ["playSessionId"] = "ps-kept", ["segment"] = 3 }.ToJsonString();
        var noSession = new JsonObject { ["kind"] = "delivery", ["playSessionId"] = string.Empty }.ToJsonString();
        File("2026-12-11.jsonl", start);
        File("2026-12-12.jsonl", request, segment, otherSegment, noSession);

        Assert.Equal(3, ProbeLogFiles.RemoveUser(_dir, Gone, null));
        Assert.Empty(Read("2026-12-11.jsonl"));
        Assert.Equal(new[] { otherSegment, noSession }, Read("2026-12-12.jsonl"));
    }

    [Fact]
    public void Removes_older_lines_that_have_only_the_name_when_the_name_is_known()
    {
        // Logs written before userId was recorded carry the name alone.
        File("2026-12-01.jsonl", Line(null, "Alice"), Line(null, "bob"), Line(Kept, "alice2"));

        var removed = ProbeLogFiles.RemoveUser(_dir, Gone, "alice");

        Assert.Equal(1, removed);
        Assert.Equal(new[] { Line(null, "bob"), Line(Kept, "alice2") }, Read("2026-12-01.jsonl"));
    }

    [Fact]
    public void A_name_only_line_stays_when_the_name_is_not_known()
    {
        File("2026-12-01.jsonl", Line(null, "alice"));

        Assert.Equal(0, ProbeLogFiles.RemoveUser(_dir, Gone, null));
        Assert.Equal(new[] { Line(null, "alice") }, Read("2026-12-01.jsonl"));
    }

    [Fact]
    public void Lines_that_are_not_json_are_kept_as_they_are()
    {
        File("2026-12-01.jsonl", "not json", Line(Gone, "alice"), "{\"cut");

        Assert.Equal(1, ProbeLogFiles.RemoveUser(_dir, Gone, null));
        Assert.Equal(new[] { "not json", "{\"cut" }, Read("2026-12-01.jsonl"));
    }

    [Fact]
    public void A_file_with_nothing_to_remove_is_not_rewritten()
    {
        File("2026-12-01.jsonl", Line(Kept, "bob"));
        var path = Path.Combine(_dir, "2026-12-01.jsonl");
        var before = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        System.IO.File.SetLastWriteTimeUtc(path, before);

        ProbeLogFiles.RemoveUser(_dir, Gone, "alice");

        // Retention deletes by last-write time; a needless rewrite would keep an old day alive.
        Assert.Equal(before, System.IO.File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void Lists_each_user_id_in_the_log_once()
    {
        File("2026-12-11.jsonl", Line(Gone, "alice"), Line(Kept, "bob"), Line(null, "carol"), "junk");
        File("2026-12-12.jsonl", Line(Gone, "alice"));

        var ids = ProbeLogFiles.UserIds(_dir).OrderBy(g => g).ToArray();

        Assert.Equal(new[] { Gone, Kept }.OrderBy(g => g).ToArray(), ids);
    }

    [Fact]
    public void A_missing_or_empty_folder_gives_nothing_and_does_not_throw()
    {
        var missing = Path.Combine(_dir, "nope");

        Assert.Empty(ProbeLogFiles.UserIds(missing));
        Assert.Equal(0, ProbeLogFiles.RemoveUser(missing, Gone, "alice"));
        Assert.Empty(ProbeLogFiles.UserIds(_dir));
    }

    [Fact]
    public void Matches_by_id_or_by_name_ignoring_case()
    {
        Assert.True(ProbeLogFiles.MatchesUser(JsonNode.Parse(Line(Gone, "x"))!.AsObject(), Gone, null));
        Assert.True(ProbeLogFiles.MatchesUser(JsonNode.Parse(Line(null, "ALICE"))!.AsObject(), Gone, "alice"));
        Assert.False(ProbeLogFiles.MatchesUser(JsonNode.Parse(Line(Kept, "alice"))!.AsObject(), Gone, null));
        Assert.False(ProbeLogFiles.MatchesUser(JsonNode.Parse(Line(null, null))!.AsObject(), Gone, "alice"));
    }

    [Fact]
    public void Playback_events_record_the_user_id()
    {
        var session = new SessionInfo(null!, null!) { UserId = Gone, UserName = "alice" };
        var e = new PlaybackProgressEventArgs { Session = session };

        var o = SessionWatcher.Describe(e);

        Assert.Equal(Gone.ToString("N"), o["userId"]?.GetValue<string>());
        Assert.Equal("alice", o["user"]?.GetValue<string>());
    }
}
