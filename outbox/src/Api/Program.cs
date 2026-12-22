using System.Security.Cryptography;
using System.Text;
using Lab.Api;
using Lab.Common;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("api");
builder.Services.AddSingleton<Faults>();
builder.Services.AddSingleton(_ => ApiDb.FromConfig(builder.Configuration));
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddSingleton<IdempotencyStore>();

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapFaults();
await app.Services.GetRequiredService<ApiDb>().CreateTables();

// Fault delays, one place each; tests shorten them with config Api:AnswerLostMs and Api:HoldBeforeCommitMs.
var answerLostMs = app.Configuration.GetValue("Api:AnswerLostMs", 3000);
var holdBeforeCommitMs = app.Configuration.GetValue("Api:HoldBeforeCommitMs", 3000);

app.MapPost("/payments", async (NewPayment? body, HttpRequest req, PaymentStore payments, IdempotencyStore keys, Faults faults, ILogger<Program> log) =>
{
    var key = req.Headers["Idempotency-Key"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(key))
        return Results.Json(new { error = "Idempotency-Key header is required" }, statusCode: 400);
    // A bad body is refused before the key is stored, so a corrected retry with the same key works.
    if (NewPayment.Check(body) is { } problem) return Results.Json(new { error = problem }, statusCode: 400);

    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body!.Canonical())));
    var claim = await keys.Claim(key, hash);
    switch (claim)
    {
        case Claim.Replay replay:
            log.LogInformation("Key {Key} already done: replaying the stored {Status} answer", key, replay.Status);
            req.HttpContext.Response.Headers["Idempotent-Replayed"] = "true";
            return Results.Text(replay.Body, "application/json", statusCode: replay.Status);
        case Claim.InProgress:
            log.LogWarning("Key {Key} is in progress: 409", key);
            return Results.Json(new { error = "a request with this key is in progress" }, statusCode: 409);
        case Claim.Mismatch:
            log.LogWarning("Key {Key} was used for a different request: 422", key);
            return Results.Json(new { error = "this key was used for a different request" }, statusCode: 422);
    }

    var token = ((Claim.New)claim).Token;
    // Claimed (the key row is committed as in_progress). holdBeforeCommit sits here, so a second request can see it.
    if (faults.On("holdBeforeCommit"))
    {
        log.LogWarning("Key {Key} stored in_progress; waiting {Ms} ms before the payment transaction (holdBeforeCommit)", key, holdBeforeCommitMs);
        await Task.Delay(holdBeforeCommitMs);
    }
    string json;
    try
    {
        if (await payments.Create(body, key, token) is not var (payment, bodyJson))
        {
            // Slower than the lease: another request took the key over. Nothing was committed; answer as the key stands now.
            log.LogWarning("Claim on key {Key} was taken over while we worked; nothing committed", key);
            if (await keys.Done(key) is { } lost)
            {
                req.HttpContext.Response.Headers["Idempotent-Replayed"] = "true";
                return Results.Text(lost.Body, "application/json", statusCode: lost.Status);
            }
            return Results.Json(new { error = "a request with this key is in progress" }, statusCode: 409);
        }
        json = bodyJson;
        log.LogInformation("Payment {Id} and its outbox row committed with key {Key}", payment.Id, key);
    }
    catch (Exception e)
    {
        log.LogError(e, "Payment transaction failed; releasing key {Key} so a retry can run", key);
        await keys.Release(key, token);
        throw;
    }
    // answerLost: committed already; the client's timeout passes before it hears.
    if (faults.On("answerLost"))
    {
        log.LogWarning("Committed; waiting {Ms} ms before answering (answerLost)", answerLostMs);
        await Task.Delay(answerLostMs);
    }
    return Results.Text(json, "application/json", statusCode: 201);
});

app.MapGet("/payments/{id:guid}", async (Guid id, PaymentStore payments) =>
    await payments.Get(id) is { } p
        ? Results.Text(PaymentStore.BodyJson(p), "application/json")
        : Results.Json(new { error = "no such payment" }, statusCode: 404));

DualWrite.Map(app);
LabRoutes.Map(app);

app.Run();
