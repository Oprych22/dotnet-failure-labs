using Lab.Common;
using Lab.Payments;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("payments");
// Polly's own event lines repeat the pipelines' log lines (Pipelines.cs), which say the same with fewer words.
builder.Logging.AddFilter("Polly", LogLevel.None);
builder.Services.AddCapacity();
builder.Services.AddFraudClients(new Uri(builder.Configuration["Fraud:Url"] ?? "http://toxiproxy:8666"));
builder.Services.AddSingleton<FraudCheck>();

var app = builder.Build();
app.UseCapacity();
app.MapGet("/health", () => "ok");

// Payments of £100 or more are checked with Fraud; smaller ones are not.
const decimal FraudThreshold = 100m;

app.MapPost("/payments", async (PaymentRequest body, HttpContext http, FraudCheck fraud, ILogger<Program> log) =>
{
    var pipeline = http.Request.Headers["Lab-Pipeline"].ToString();
    if (!Pipelines.Names.Contains(pipeline))
        return Results.BadRequest(new { error = $"Lab-Pipeline must be one of: {string.Join(", ", Pipelines.Names)}" });
    if (body.Amount is not > 0 || string.IsNullOrWhiteSpace(body.Currency) || string.IsNullOrWhiteSpace(body.Payee))
        return Results.BadRequest(new { error = "amount (above 0), currency and payee are needed" });

    var id = Guid.NewGuid();
    var amount = body.Amount.Value;
    if (amount < FraudThreshold)
        return Results.Created($"/payments/{id}", new { id, amount, verdict = "not-checked", fraud_ms = (double?)null });

    var outcome = await fraud.Run(pipeline, id, amount, http.RequestAborted);
    if (outcome.Ok)
        return Results.Created($"/payments/{id}", new { id, amount, verdict = "ok", fraud_ms = outcome.Ms });

    // Fail closed: a payment is not accepted unchecked.
    log.LogWarning("Payment {Id} refused: {Reason}", id, outcome.Reason);
    http.Response.Headers.RetryAfter = "1";
    return Results.Json(new { error = "fraud check failed", reason = outcome.Reason }, statusCode: 503);
});

app.MapGet("/lab/inflight", (InFlight inFlight) => new { inflight = inFlight.Now });

app.MapGet("/lab/breaker", (Breakers breakers) => new { breaker = breakers.State("breaker"), standard = breakers.State("standard") });

// Answers once no request holds a permit, or after 10 s with the number still in flight. Then closes both breakers,
// so a call still failing while it waited cannot leave one open.
app.MapPost("/lab/reset", async (InFlight inFlight, Breakers breakers) =>
{
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (inFlight.Now > 0 && DateTime.UtcNow < deadline)
        await Task.Delay(100);
    await breakers.CloseAll();
    return Results.Ok(new { inflight = inFlight.Now });
});

app.Run();

namespace Lab.Payments
{
    public record PaymentRequest(decimal? Amount, string? Currency, string? Payee);
}
