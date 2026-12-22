using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Lab.Approvals;

namespace Lab.Tests;

/// Stands in for Keycloak, Payments and Ledger, told apart by host name. Records what Approvals sent.
public sealed class FakeBackends : HttpMessageHandler
{
    public ConcurrentDictionary<string, string[]> Groups { get; } = new();
    public ConcurrentDictionary<Guid, object> Payments { get; } = new();
    public bool KeycloakDown { get; set; }
    public bool PaymentsDown { get; set; }

    /// When set, answers in place of the real thing: a broken body to see Approvals fail closed.
    public string? PaymentsBody { get; set; }
    public string? LedgerBody { get; set; }
    public string? ServiceTokenBody { get; set; }
    /// The token the fake Keycloak hands out on a token exchange, or the error status it answers instead.
    public string ExchangedToken { get; set; } = TestTokens.Make("ledger", azp: "approvals-svc");
    public HttpStatusCode? ExchangeRefusedWith { get; set; }
    public List<string> ExchangeForms { get; } = [];
    public int GroupCalls;
    public int TokenCalls;
    public List<(string? Authorization, string Body)> LedgerCalls { get; } = [];
    public List<string?> PaymentsAuthorization { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var auth = request.Headers.Authorization?.ToString();
        switch (uri.Host)
        {
            case "keycloak" when KeycloakDown:
                throw new HttpRequestException("Connection refused (keycloak:8080)");
            case "keycloak" when uri.AbsolutePath == "/realms/lab/protocol/openid-connect/token":
                Interlocked.Increment(ref TokenCalls);
                var form = await request.Content!.ReadAsStringAsync(ct);
                if (form.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Atoken-exchange"))
                {
                    ExchangeForms.Add(form);
                    return ExchangeRefusedWith is { } refused
                        ? Json(new { error = "invalid_request", error_description = "not allowed" }, refused)
                        : Json(new { access_token = ExchangedToken, expires_in = 300 });
                }
                var client = form.Split('&').First(p => p.StartsWith("client_id="))["client_id=".Length..];
                if (client == "approvals-svc" && ServiceTokenBody != null)
                    return Raw(ServiceTokenBody);
                return Json(new { access_token = TestTokens.Make("ledger", azp: client), expires_in = 300 });
            case "keycloak" when uri.AbsolutePath.StartsWith("/admin/realms/lab/users/"):
                Interlocked.Increment(ref GroupCalls);
                var sub = uri.AbsolutePath.Split('/')[5];
                var names = Groups.GetValueOrDefault(sub, []);
                return Json(names.Select(n => new { name = n, path = "/" + n }));
            case "payments" when PaymentsDown:
                throw new HttpRequestException("Connection refused (payments:8080)");
            case "payments":
                PaymentsAuthorization.Add(auth);
                if (PaymentsBody != null)
                    return Raw(PaymentsBody);
                var id = Guid.Parse(uri.AbsolutePath.Split('/')[2]);
                return Payments.TryGetValue(id, out var p) ? Json(p) : new HttpResponseMessage(HttpStatusCode.NotFound);
            case "ledger":
                var body = await request.Content!.ReadAsStringAsync(ct);
                lock (LedgerCalls)
                    LedgerCalls.Add((auth, body));
                if (LedgerBody != null)
                    return Raw(LedgerBody, HttpStatusCode.Created);
                var entry = JsonDocument.Parse(body).RootElement;
                return Json(new
                {
                    id = Guid.NewGuid(),
                    paymentId = entry.GetProperty("paymentId").GetGuid(),
                    amount = entry.GetProperty("amount").GetDecimal(),
                    onBehalfOf = entry.TryGetProperty("onBehalfOf", out var who) ? who.GetString() : null,
                    writtenBy = "approvals-svc",
                }, HttpStatusCode.Created);
            default:
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }
    }

    private static HttpResponseMessage Raw(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(o) };
}

/// A clock the test moves by hand.
public sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class MemoryApprovalStore : IApprovalStore
{
    public Dictionary<string, decimal> Limits { get; } = new()
    {
        ["decc30ae-6eb3-46ae-8d1b-6ab42315fd8a"] = 10000m, // priya
    };

    public ConcurrentDictionary<Guid, string> Approved { get; } = new();

    public Task<decimal?> Limit(string sub) =>
        Task.FromResult(Limits.TryGetValue(sub, out var l) ? l : (decimal?)null);

    public Task<bool> Claim(Guid paymentId, string approvedBy) =>
        Task.FromResult(Approved.TryAdd(paymentId, approvedBy));

    public Task Release(Guid paymentId)
    {
        Approved.TryRemove(paymentId, out _);
        return Task.CompletedTask;
    }

    public Task Recorded(Guid paymentId, Guid ledgerEntry) => Task.CompletedTask;
}
