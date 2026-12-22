using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lab.Approvals;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

/// The approve endpoint and /whoami, with Keycloak, Payments and Ledger faked (FakeBackends).
public class ApproveTests
{
    private const string Sam = "ffa9fbec-0a71-4336-8f05-a0ddeb5b03c1";
    private const string Priya = "decc30ae-6eb3-46ae-8d1b-6ab42315fd8a";

    private static readonly string PriyaToken = TestTokens.Make("payments-api", sub: Priya, groups: ["approver"]);

    private sealed class Lab : IAsyncDisposable
    {
        public FakeBackends Backends { get; } = new();
        public MemoryApprovalStore Store { get; } = new();
        public LabFactory<Entry> App { get; }

        public Lab()
        {
            Backends.Groups[Priya] = ["approver"];
            App = new LabFactory<Entry>(s =>
            {
                s.AddSingleton<IApprovalStore>(Store);
                foreach (var name in new[] { "keycloak", "payments", "ledger" })
                    s.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => Backends);
            });
        }

        public Guid AddPayment(string createdBy = Sam, decimal amount = 5000)
        {
            var id = Guid.NewGuid();
            Backends.Payments[id] = new { id, amount, currency = "GBP", org = "acme", createdBy };
            return id;
        }

        public async Task<(HttpStatusCode, JsonElement)> Send(HttpMethod method, string path, string token)
        {
            var client = App.CreateClient();
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, JsonDocument.Parse(text).RootElement);
        }

        public Task<(HttpStatusCode, JsonElement)> Approve(Guid id, string token) =>
            Send(HttpMethod.Post, $"/payments/{id}/approve", token);

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    [Fact]
    public async Task Priya_approves_and_the_ledger_is_written_on_her_behalf_with_the_service_token()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();

        var (status, body) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("allowed").GetBoolean());
        Assert.Equal(id, body.GetProperty("ledgerEntry").GetProperty("paymentId").GetGuid());
        // Payments was asked with Priya's own token; the ledger with a token Approvals got for itself.
        Assert.Equal($"Bearer {PriyaToken}", Assert.Single(lab.Backends.PaymentsAuthorization));
        var (auth, sent) = Assert.Single(lab.Backends.LedgerCalls);
        Assert.NotEqual($"Bearer {PriyaToken}", auth);
        var entry = JsonDocument.Parse(sent).RootElement;
        Assert.Equal(Priya, entry.GetProperty("onBehalfOf").GetString());
        Assert.Equal(5000m, entry.GetProperty("amount").GetDecimal());
        // The decision and the service token's claims (never the token itself) are logged.
        var logs = lab.App.Logs.Lines.ToArray();
        Assert.Contains(logs, l => l.Contains("Decision: allowed") && l.Contains(Priya) && l.Contains("limit 10000"));
        Assert.Contains(logs, l => l.Contains("Service token claims") && l.Contains("\"azp\":\"approvals-svc\""));
        Assert.DoesNotContain(logs, l => l.Contains(auth!["Bearer ".Length..]));
    }

    // Both audiences, as Keycloak puts them on a user's token (README F2).
    private static readonly string PriyaTokenForApprovals = TestTokens.Make("payments-api", sub: Priya,
        groups: ["approver"], claims: new Dictionary<string, object> { ["aud"] = new[] { "payments-api", "approvals-svc" } });

    [Fact]
    public async Task Token_naming_approvals_svc_is_exchanged_and_the_ledger_gets_no_onBehalfOf()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();

        var (status, _) = await lab.Approve(id, PriyaTokenForApprovals);

        Assert.Equal(HttpStatusCode.OK, status);
        var form = Assert.Single(lab.Backends.ExchangeForms);
        Assert.Contains("audience=ledger", form);
        Assert.Contains("subject_token=", form);
        var (auth, sent) = Assert.Single(lab.Backends.LedgerCalls);
        Assert.Equal($"Bearer {lab.Backends.ExchangedToken}", auth);
        Assert.False(JsonDocument.Parse(sent).RootElement.TryGetProperty("onBehalfOf", out _));
        Assert.Contains(lab.App.Logs.Lines, l => l.Contains("Exchanged token claims sent to the ledger"));
    }

    [Fact]
    public async Task Token_without_approvals_svc_keeps_the_service_token_and_onBehalfOf()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();

        var (status, _) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(lab.Backends.ExchangeForms);
        var (_, sent) = Assert.Single(lab.Backends.LedgerCalls);
        Assert.Equal(Priya, JsonDocument.Parse(sent).RootElement.GetProperty("onBehalfOf").GetString());
    }

    [Fact]
    public async Task Refused_exchange_is_502_and_gives_the_row_back()
    {
        await using var lab = new Lab();
        lab.Backends.ExchangeRefusedWith = HttpStatusCode.BadRequest;
        var id = lab.AddPayment();

        var (status, body) = await lab.Approve(id, PriyaTokenForApprovals);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.False(body.GetProperty("allowed").GetBoolean());
        Assert.Equal("could not exchange your token", body.GetProperty("reason").GetString());
        Assert.Empty(lab.Backends.LedgerCalls);
        Assert.False(lab.Store.Approved.ContainsKey(id));
        Assert.Contains(lab.App.Logs.Lines, l => l.Contains("invalid_request"));
    }

    [Fact]
    public async Task A_refusal_is_403_with_the_reason_and_nothing_reaches_the_ledger()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment(amount: 20000);

        var (status, body) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.False(body.GetProperty("allowed").GetBoolean());
        Assert.Equal("over your approval limit", body.GetProperty("reason").GetString());
        Assert.Empty(lab.Backends.LedgerCalls);
    }

    [Fact]
    public async Task A_second_approval_of_the_same_payment_is_refused()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();
        await lab.Approve(id, PriyaToken);

        var (status, body) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("already approved", body.GetProperty("reason").GetString());
        Assert.Single(lab.Backends.LedgerCalls);
    }

    [Fact]
    public async Task No_such_payment_is_404()
    {
        await using var lab = new Lab();

        var (status, body) = await lab.Approve(Guid.NewGuid(), PriyaToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.False(body.GetProperty("allowed").GetBoolean());
        Assert.Equal("no such payment", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Keycloak_down_refuses_and_says_the_check_could_not_be_made()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();
        lab.Backends.KeycloakDown = true;

        var (status, body) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("could not check", body.GetProperty("reason").GetString());
        Assert.Empty(lab.Backends.LedgerCalls);
    }

    [Fact]
    public async Task Whoami_reads_the_token_and_never_asks_keycloak()
    {
        await using var lab = new Lab();
        lab.Backends.Groups[Priya] = []; // removed from the group since her token was issued

        var (status, body) = await lab.Send(HttpMethod.Get, "/whoami", PriyaToken);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("approverPerToken").GetBoolean());
        Assert.Equal(Priya, body.GetProperty("claims").GetProperty("sub").GetString());
        Assert.Equal("approver", body.GetProperty("claims").GetProperty("groups")[0].GetString());
        Assert.Equal(0, lab.Backends.GroupCalls);
    }

    [Fact]
    public async Task Refusals_on_the_token_alone_never_ask_keycloak()
    {
        await using var lab = new Lab();
        var priyas = lab.AddPayment(createdBy: Priya);
        var sams = lab.AddPayment();

        var (ownStatus, own) = await lab.Approve(priyas, PriyaToken);
        var (samStatus, sam) = await lab.Approve(sams, TestTokens.Make("payments-api", groups: ["creator"]));

        Assert.Equal(HttpStatusCode.Forbidden, ownStatus);
        Assert.Equal("four eyes: you created it", own.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, samStatus);
        Assert.Equal("not an approver (token)", sam.GetProperty("reason").GetString());
        Assert.Equal(0, lab.Backends.GroupCalls);
        Assert.Contains(lab.App.Logs.Lines, l => l.Contains("Decision: refused (four eyes") && l.Contains("not asked"));
    }

    [Fact]
    public async Task One_decision_line_per_approve_and_never_allowed_before_already_approved()
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();
        await lab.Approve(id, PriyaToken);
        await lab.Approve(id, PriyaToken);

        var decisions = lab.App.Logs.Lines.Where(l => l.StartsWith("Decision:")).ToArray();
        Assert.Equal(2, decisions.Length);
        Assert.StartsWith("Decision: allowed", decisions[0]);
        Assert.StartsWith("Decision: refused (already approved)", decisions[1]);
    }

    [Theory]
    [InlineData("not json")]                 // the ledger said 201 with a body that is not an entry
    [InlineData("{\"no\":\"id\"}")]
    public async Task A_bad_ledger_answer_is_502_and_the_approval_is_given_back(string ledgerBody)
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();
        lab.Backends.LedgerBody = ledgerBody;

        var (status, body) = await lab.Approve(id, PriyaToken);
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.False(body.GetProperty("allowed").GetBoolean());
        Assert.Empty(lab.Store.Approved);

        lab.Backends.LedgerBody = null;
        var (again, _) = await lab.Approve(id, PriyaToken);
        Assert.Equal(HttpStatusCode.OK, again);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"expires_in\":300}")]          // no access_token
    [InlineData("{\"access_token\":\"x\",\"expires_in\":300}")] // not a JWT
    public async Task A_bad_service_token_is_502_and_the_approval_is_given_back(string tokenBody)
    {
        await using var lab = new Lab();
        var id = lab.AddPayment();
        lab.Backends.ServiceTokenBody = tokenBody;

        var (status, _) = await lab.Approve(id, PriyaToken);
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Empty(lab.Store.Approved);
        Assert.Empty(lab.Backends.LedgerCalls);

        lab.Backends.ServiceTokenBody = null;
        var (again, _) = await lab.Approve(id, PriyaToken);
        Assert.Equal(HttpStatusCode.OK, again);
    }

    [Fact]
    public async Task Payments_down_is_502()
    {
        await using var lab = new Lab();
        lab.Backends.PaymentsDown = true;

        var (status, body) = await lab.Approve(Guid.NewGuid(), PriyaToken);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("could not read the payment", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_payment_that_is_not_json_is_502()
    {
        await using var lab = new Lab();
        lab.Backends.PaymentsBody = "<html>oops</html>";

        var (status, _) = await lab.Approve(Guid.NewGuid(), PriyaToken);

        Assert.Equal(HttpStatusCode.BadGateway, status);
    }

    [Fact]
    public async Task A_payment_without_a_creator_is_refused()
    {
        await using var lab = new Lab();
        var id = Guid.NewGuid();
        lab.Backends.PaymentsBody = $"{{\"id\":\"{id}\",\"amount\":5000,\"org\":\"acme\"}}";

        var (status, _) = await lab.Approve(id, PriyaToken);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(lab.Backends.LedgerCalls);
        Assert.Equal(0, lab.Backends.GroupCalls);
    }
}
