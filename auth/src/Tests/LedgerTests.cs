using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Net.Http.Headers;
using Lab.Ledger;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

public class LedgerTests
{
    private const string Priya = "decc30ae-6eb3-46ae-8d1b-6ab42315fd8a";

    private static async Task<(HttpStatusCode, IReadOnlyCollection<string>)> PostEntry(
        string token, object? body = null)
    {
        var (status, logs, _) = await PostEntryFull(token, body);
        return (status, logs);
    }

    private static async Task<(HttpStatusCode Status, IReadOnlyCollection<string> Logs, JsonElement Body)> PostEntryFull(
        string token, object? body = null)
    {
        await using var app = new LabFactory<Entry>(s => s.AddSingleton<ILedgerStore, MemoryLedgerStore>());
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.PostAsJsonAsync("/entries",
            body ?? new { paymentId = Guid.NewGuid(), amount = 5000m, onBehalfOf = Priya });
        var json = response.Content.Headers.ContentLength > 0
            ? await response.Content.ReadFromJsonAsync<JsonElement>() : default;
        return (response.StatusCode, app.Logs.Lines.ToArray(), json);
    }

    // The shape Keycloak issues on token exchange (README F4): sub is the user, azp approvals-svc, and a sid
    // claim because a user session stands behind it.
    private static string ExchangedToken(string sub = Priya) => TestTokens.Make(audience: "ledger",
        azp: "approvals-svc", sub: sub, org: null, claims: new Dictionary<string, object> { ["sid"] = Guid.NewGuid().ToString() });

    // approvals-svc's own client-credentials token (F4): sub is its service account, no sid.
    private static string ServiceToken() => TestTokens.Make(audience: "ledger", azp: "approvals-svc",
        sub: "5c1a1c7e-0000-4000-8000-000000000001", org: null);

    private static string LedgerToken(string azp) => TestTokens.Make(audience: "ledger", azp: azp);

    [Fact]
    public async Task Payments_web_token_is_403_with_the_reason_logged()
    {
        var (status, logs) = await PostEntry(LedgerToken("payments-web"));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains(logs, l => l.Contains("azp payments-web") && l.Contains("not approvals-svc"));
    }

    [Fact]
    public async Task Approvals_svc_token_is_201()
    {
        var (status, _) = await PostEntry(LedgerToken("approvals-svc"));
        Assert.Equal(HttpStatusCode.Created, status);
    }

    [Fact]
    public async Task Token_for_the_payments_api_is_401_and_says_so()
    {
        var (status, logs) = await PostEntry(TestTokens.Make("payments-api"));
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(logs, l => l.Contains("401 at the ledger: wrong audience"));
    }

    [Fact]
    public async Task Exchanged_token_names_the_user_from_sub()
    {
        var (status, _, json) = await PostEntryFull(ExchangedToken(),
            new { paymentId = Guid.NewGuid(), amount = 5000m });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(Priya, json.GetProperty("onBehalfOf").GetString());
        Assert.Equal("keycloak", json.GetProperty("vouchedBy").GetString());
    }

    [Fact]
    public async Task Exchanged_token_with_a_different_onBehalfOf_is_403()
    {
        var (status, logs, _) = await PostEntryFull(ExchangedToken(),
            new { paymentId = Guid.NewGuid(), amount = 5000m, onBehalfOf = TestTokens.Sam });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains(logs, l => l.Contains("does not match"));
    }

    [Fact]
    public async Task Service_token_still_takes_onBehalfOf_from_the_body()
    {
        var (status, _, json) = await PostEntryFull(ServiceToken());
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(Priya, json.GetProperty("onBehalfOf").GetString());
        Assert.Equal("approvals-svc", json.GetProperty("vouchedBy").GetString());
    }

    [Fact]
    public async Task Service_token_without_onBehalfOf_is_400()
    {
        var (status, _) = await PostEntry(ServiceToken(), new { paymentId = Guid.NewGuid(), amount = 5000m });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData(5000, null)]
    [InlineData(0, Priya)]
    [InlineData(-1, Priya)]
    public async Task Missing_onBehalfOf_or_no_amount_is_400(int amount, string? onBehalfOf)
    {
        var (status, _) = await PostEntry(LedgerToken("approvals-svc"),
            new { paymentId = Guid.NewGuid(), amount = (decimal)amount, onBehalfOf });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}

public sealed class MemoryLedgerStore : ILedgerStore
{
    public List<LedgerEntry> Entries { get; } = [];

    public Task Add(LedgerEntry entry)
    {
        Entries.Add(entry);
        return Task.CompletedTask;
    }
}
