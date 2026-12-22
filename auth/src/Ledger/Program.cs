using System.Security.Claims;
using Lab.Common;
using Lab.Ledger;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("ledger");
builder.Services.AddLabJwt("ledger", o => o.Events = Rejections.Logged("ledger"));
builder.Services.AddSingleton<ILedgerStore>(_ => PgLedgerStore.FromEnvironment());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => "ok");
if (app.Services.GetRequiredService<ILedgerStore>() is PgLedgerStore pg)
    await pg.CreateTable();

app.MapPost("/entries", async (NewEntry body, ClaimsPrincipal user, ILedgerStore store, ILogger<Program> log) =>
{
    // A valid token for the ledger is not enough: only the Approvals service may write. azp names the client
    // that asked Keycloak for the token.
    var azp = user.FindFirstValue("azp");
    if (azp != "approvals-svc")
    {
        log.LogWarning("403 at the ledger: azp {Azp} is not approvals-svc (on behalf of {OnBehalfOf})",
            azp, body.OnBehalfOf);
        return Results.Json(new { error = "only approvals-svc may write to the ledger", azp }, statusCode: 403);
    }

    if (body.Amount <= 0)
        return Results.BadRequest(new { error = "amount must be above 0" });

    // Who is the user, and who vouches for that? An exchanged token carries the user in sub, so the body
    // may leave onBehalfOf out, but if it names someone else the request is refused. approvals-svc's own token
    // says nothing about a user: the body's onBehalfOf is only approvals-svc's word.
    string onBehalfOf, vouchedBy;
    if (Exchanged(user))
    {
        onBehalfOf = user.FindFirstValue("sub")!;
        vouchedBy = "keycloak";
        if (body.OnBehalfOf is { } claimed && claimed != onBehalfOf)
        {
            log.LogWarning("403 at the ledger: onBehalfOf {Claimed} does not match the token's sub {Sub}",
                claimed, onBehalfOf);
            return Results.Json(new { error = "onBehalfOf does not match the token's sub" }, statusCode: 403);
        }
    }
    else
    {
        if (string.IsNullOrWhiteSpace(body.OnBehalfOf))
            return Results.BadRequest(new { error = "onBehalfOf must be set" });
        onBehalfOf = body.OnBehalfOf;
        vouchedBy = "approvals-svc";
    }

    log.LogInformation(
        "Entry for payment {PaymentId} of {Amount} from azp {Azp} on behalf of {OnBehalfOf}, vouched by {VouchedBy}",
        body.PaymentId, body.Amount, azp, onBehalfOf, vouchedBy);
    var entry = new LedgerEntry(Guid.NewGuid(), body.PaymentId, body.Amount, onBehalfOf, WrittenBy: azp,
        VouchedBy: vouchedBy);
    await store.Add(entry);
    return Results.Created($"/entries/{entry.Id}", entry);
}).RequireAuthorization();

app.Run();

// Keycloak's token exchange keeps the user's session: the token has sub = the user and a sid claim (README F4).
// approvals-svc's own client-credentials token has sub = its service account and no sid.
static bool Exchanged(ClaimsPrincipal user) => user.FindFirstValue("sid") != null;

record NewEntry(Guid PaymentId, decimal Amount, string? OnBehalfOf);
