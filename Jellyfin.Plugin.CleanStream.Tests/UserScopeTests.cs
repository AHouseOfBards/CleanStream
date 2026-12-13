using Xunit;

namespace Jellyfin.Plugin.CleanStream.Tests;

/// <summary>"Only manage these users": who CleanStream may act for.</summary>
public class UserScopeTests
{
    private static readonly Guid Bard = Guid.Parse("8615867e36174ad38d62639b3bdc1305");
    private static readonly Guid BardTest = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly Guid OtherProfile = Guid.NewGuid();

    // Bonfire's answer: BardTest is Bard's profile, OtherProfile is Other's; everyone else is their own main account.
    private static Task<Guid> MainOf(Guid id, CancellationToken _) =>
        Task.FromResult(id == BardTest ? Bard : id == OtherProfile ? Other : id);

    private static Task<bool> Managed(Guid user, params string[] list) =>
        UserScope.IsManagedAsync(user, UserScope.Parse(list), MainOf, CancellationToken.None);

    // Owner, 2026-12-12: the list is a beta gate, and the released plugin has none. Until then CleanStream changes
    // playback only for users someone ticked; an empty list must never mean everyone.
    [Fact]
    public async Task An_empty_list_manages_nobody()
    {
        Assert.False(await Managed(Bard));
        Assert.False(await Managed(Other));
        Assert.False(await Managed(Other, " ", string.Empty));
    }

    [Fact]
    public async Task Only_listed_users_are_managed()
    {
        Assert.True(await Managed(Bard, Bard.ToString("N")));
        Assert.False(await Managed(Other, Bard.ToString("N")));
    }

    [Fact]
    public async Task Both_id_formats_are_read()
    {
        Assert.True(await Managed(Bard, Bard.ToString("D")));
        Assert.True(await Managed(Bard, Bard.ToString("N").ToUpperInvariant()));
    }

    [Fact]
    public async Task A_profile_follows_its_main_account()
    {
        Assert.True(await Managed(BardTest, Bard.ToString("N")));
        Assert.False(await Managed(OtherProfile, Bard.ToString("N")));
    }

    [Fact]
    public async Task A_list_of_typos_manages_nobody_rather_than_everyone()
    {
        Assert.False(await Managed(Bard, "Bard"));
        Assert.False(await Managed(Other, "not-a-guid", "00000000-0000-0000-0000-000000000000"));
    }

    [Fact]
    public async Task A_failed_household_lookup_keeps_a_profile_out()
    {
        var list = UserScope.Parse(new[] { Bard.ToString("N") });
        Assert.False(await UserScope.IsManagedAsync(BardTest, list, (_, _) => throw new TimeoutException(), CancellationToken.None));
        Assert.True(await UserScope.IsManagedAsync(Bard, list, (_, _) => throw new TimeoutException(), CancellationToken.None));
    }

    [Fact]
    public async Task No_user_is_never_a_listed_user()
    {
        Assert.False(await Managed(Guid.Empty, Bard.ToString("N")));
    }
}
