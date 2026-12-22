using Lab.Approvals;

namespace Lab.Tests;

/// CurrentGroups asks Keycloak whether a user is in `approver` now, and keeps the answer for 30 s per user.
public class CurrentGroupsTests
{
    private const string Priya = "decc30ae-6eb3-46ae-8d1b-6ab42315fd8a";
    private const string Lee = "d0efe017-d84a-4a59-953c-017cf66dd3db";

    private static (CurrentGroups, FakeBackends, FakeClock) Make()
    {
        var keycloak = new FakeBackends();
        keycloak.Groups[Priya] = ["approver"];
        keycloak.Groups[Lee] = ["approver"];
        var clock = new FakeClock();
        var http = new HttpClient(keycloak) { BaseAddress = new Uri("http://keycloak:8080") };
        var reader = new ClientToken(http, "approvals-reader", "not-a-secret", clock);
        return (new CurrentGroups(http, reader, clock), keycloak, clock);
    }

    [Fact]
    public void The_cache_is_30_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), CurrentGroups.CacheFor);
    }

    [Fact]
    public async Task Keeps_the_answer_for_30_seconds_then_asks_again()
    {
        var (groups, keycloak, clock) = Make();
        Assert.True(await groups.IsApprover(Priya));
        Assert.Equal(1, keycloak.GroupCalls);

        // Priya leaves the group. For the rest of the 30 s Approvals still believes the old answer.
        keycloak.Groups[Priya] = [];
        clock.Now += TimeSpan.FromSeconds(29);
        Assert.True(await groups.IsApprover(Priya));
        Assert.Equal(1, keycloak.GroupCalls);

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(await groups.IsApprover(Priya));
        Assert.Equal(2, keycloak.GroupCalls);
    }

    [Fact]
    public async Task Each_user_has_their_own_entry()
    {
        var (groups, keycloak, _) = Make();
        await groups.IsApprover(Priya);
        await groups.IsApprover(Lee);
        await groups.IsApprover(Priya);
        Assert.Equal(2, keycloak.GroupCalls);
    }

    [Fact]
    public async Task Fails_closed_when_keycloak_cannot_be_reached()
    {
        var (groups, keycloak, _) = Make();
        keycloak.KeycloakDown = true;
        await Assert.ThrowsAsync<CannotCheckGroups>(() => groups.IsApprover(Priya));

        // A failure is not remembered: the next call asks again.
        keycloak.KeycloakDown = false;
        Assert.True(await groups.IsApprover(Priya));
    }

    [Fact]
    public async Task The_reader_token_is_reused_until_30_seconds_before_it_expires()
    {
        var (groups, keycloak, clock) = Make();
        await groups.IsApprover(Priya);
        clock.Now += TimeSpan.FromSeconds(31);
        await groups.IsApprover(Priya);
        Assert.Equal(1, keycloak.TokenCalls); // 300 s token, 31 s old

        clock.Now += TimeSpan.FromSeconds(240); // 271 s old: within 30 s of expiry
        await groups.IsApprover(Priya);
        Assert.Equal(2, keycloak.TokenCalls);
    }
}
