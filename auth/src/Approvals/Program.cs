using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Lab.Approvals;
using Lab.Common;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("approvals");
builder.Services.AddLabJwt("payments-api"); // the user's token, passed on by the gateway
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IApprovalStore>(_ => PgApprovalStore.FromEnvironment());

// Three neighbours inside the lab network. Secrets come from the environment (compose.yaml), never from a file here.
// Keycloak gets 5 s: a hung Keycloak means "could not check", and so no, quickly.
builder.Services.AddHttpClient("keycloak", c =>
{
    c.BaseAddress = new Uri("http://keycloak:8080");
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHttpClient("payments", c => c.BaseAddress = new Uri("http://payments:8080"));
builder.Services.AddHttpClient("ledger", c => c.BaseAddress = new Uri("http://ledger:8080"));
builder.Services.AddSingleton(sp => new CurrentGroups(
    Http(sp, "keycloak"),
    new ClientToken(Http(sp, "keycloak"), "approvals-reader", Environment.GetEnvironmentVariable("READER_SECRET"),
        sp.GetRequiredService<TimeProvider>()),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new TokenExchange(
    Http(sp, "keycloak"), "approvals-svc", Environment.GetEnvironmentVariable("SVC_SECRET")));
builder.Services.AddSingleton(sp => new LedgerClient(
    Http(sp, "ledger"),
    new ClientToken(Http(sp, "keycloak"), "approvals-svc", Environment.GetEnvironmentVariable("SVC_SECRET"),
        sp.GetRequiredService<TimeProvider>()),
    sp.GetRequiredService<TokenExchange>(),
    sp.GetRequiredService<ILogger<LedgerClient>>()));
builder.Services.AddSingleton(sp => new PaymentsClient(Http(sp, "payments")));

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => "ok");

app.MapPost("/payments/{id:guid}/approve", async (Guid id, HttpRequest http, ClaimsPrincipal user,
    PaymentsClient payments, IApprovalStore store, CurrentGroups groups, LedgerClient ledger, ILogger<Program> log) =>
{
    // Who is asking comes from the token, as the gateway let it through.
    var caller = new Caller(user.FindFirstValue("sub") ?? "", user.FindFirstValue("org") ?? "",
        user.FindAll("groups").Select(c => c.Value).ToList());
    if (caller.Sub == "" || caller.Org == "")
        return Answer(HttpStatusCode.Forbidden, "the token does not say who you are or for which company");

    // The payment, read with the caller's own token. One that does not say who made it is refused.
    Payment? read;
    try
    {
        read = await payments.Find(id, AuthenticationHeaderValue.Parse(http.Headers.Authorization!));
    }
    catch (Exception e)
    {
        log.LogWarning("Could not read payment {PaymentId}: {Why}", id, e.Message);
        return Answer(HttpStatusCode.BadGateway, "could not read the payment");
    }
    if (read is null)
        return Answer(HttpStatusCode.NotFound, "no such payment");
    Payment payment = read;
    if (string.IsNullOrEmpty(payment.CreatedBy) || string.IsNullOrEmpty(payment.Org))
        return Answer(HttpStatusCode.Forbidden, "the payment does not say who created it or for which company");
    var limit = await store.Limit(caller.Sub);

    // The checks the token and the database can answer come first: Keycloak is asked only if they all pass.
    var onTheToken = Rules.MayApprove(caller, payment, limit, approverNow: true);
    if (!onTheToken.Allowed)
        return Refuse(onTheToken.Reason, asked: "not asked");

    // Keycloak, now. If it cannot be asked: no.
    bool approverNow;
    try
    {
        approverNow = await groups.IsApprover(caller.Sub);
    }
    catch (CannotCheckGroups e)
    {
        return Refuse("could not check your groups now, so no", asked: $"could not ask ({e.Message})");
    }
    var decision = Rules.MayApprove(caller, payment, limit, approverNow);
    if (!decision.Allowed)
        return Refuse(decision.Reason, asked: approverNow.ToString());

    // One approval per payment: the row in approvals.approvals is taken before the ledger is written.
    if (!await store.Claim(id, caller.Sub))
        return Refuse("already approved", asked: approverNow.ToString());
    LogDecision("allowed", decision.Reason, approverNow.ToString());

    // The ledger. A token that names approvals-svc is exchanged for one made for the ledger; any other gets
    // Approvals' own token, on behalf of the caller. Any failure gives the row back.
    var userToken = TokenExchange.Exchangeable(user) ? http.Headers.Authorization.ToString()["Bearer ".Length..] : null;
    (Guid Id, JsonElement Entry) written;
    try
    {
        written = await ledger.Write(payment.Id, payment.Amount, onBehalfOf: caller.Sub, userToken);
    }
    catch (CannotExchange e)
    {
        // No fallback to the service token: that would hide that the user's token was refused.
        await store.Release(id);
        log.LogWarning("Token exchange for {PaymentId} refused, approval given back: {Why}", id, e.Message);
        return Answer(HttpStatusCode.BadGateway, "could not exchange your token");
    }
    catch (Exception e)
    {
        // A timeout leaves it unknown whether the ledger wrote. Giving the row back could then let a second entry
        // through; a real system sends an idempotency key so the ledger can say "already have it" (lab 2).
        await store.Release(id);
        log.LogWarning("The ledger write for {PaymentId} failed, approval given back: {Why}", id, e.Message);
        return Answer(HttpStatusCode.BadGateway, "could not write to the ledger");
    }
    await store.Recorded(id, written.Id);
    return Results.Ok(new { allowed = true, reason = decision.Reason, ledgerEntry = written.Entry });

    // One line per decision, with every input, for the page to show next to the call.
    void LogDecision(string outcome, string reason, string approverNowText) => log.LogInformation(
        "Decision: {Outcome} ({Reason}) for {Sub} of {Org}, groups in token [{Groups}]; payment {PaymentId} of " +
        "{PaymentOrg} created by {CreatedBy} for {Amount}; limit {Limit}; approver now {ApproverNow}",
        outcome, reason, caller.Sub, caller.Org, string.Join(",", caller.GroupsInToken), payment.Id, payment.Org,
        payment.CreatedBy, payment.Amount, limit?.ToString() ?? "none", approverNowText);

    IResult Refuse(string reason, string asked)
    {
        LogDecision("refused", reason, asked);
        return Answer(HttpStatusCode.Forbidden, reason);
    }
}).RequireAuthorization();

// What the token says, and nothing else: it never asks Keycloak, so it can be out of date (step 9 of the page).
app.MapGet("/whoami", (ClaimsPrincipal user) =>
{
    var claims = user.Claims.GroupBy(c => c.Type).ToDictionary(
        g => g.Key,
        g => g.Key == "groups" || g.Count() > 1 ? g.Select(c => c.Value).ToArray() : (object)g.First().Value);
    return Results.Ok(new { approverPerToken = user.HasClaim("groups", "approver"), claims });
}).RequireAuthorization();

app.Run();

static HttpClient Http(IServiceProvider sp, string name) =>
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(name);

static IResult Answer(HttpStatusCode status, string reason) =>
    Results.Json(new { allowed = false, reason }, statusCode: (int)status);
