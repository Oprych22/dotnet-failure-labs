using Lab.Common;
using Lab.Fraud;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("fraud");
builder.Services.AddSingleton<Faults>();

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapFaults();

// Every call is counted, the refused ones too: the lab reads the count to see how much work reached Fraud.
var calls = 0;

app.MapPost("/check", (CheckRequest body, Faults faults, ILogger<Program> log) =>
{
    Interlocked.Increment(ref calls);
    // `fail`: a number n refuses the next n calls; `true` refuses every call. The number case goes first,
    // because On is also true for a number above 0.
    var refuse = faults.Number("fail") is not null ? faults.TakeOne("fail") : faults.On("fail");
    if (refuse)
    {
        log.LogWarning("Refused {PaymentId}: overloaded", body.PaymentId);
        return Results.Json(new { error = "overloaded" }, statusCode: 503);
    }
    // A stable score from the payment id, so the same payment always gets the same answer.
    var score = (int)(BitConverter.ToUInt32(body.PaymentId.ToByteArray(), 0) % 101);
    log.LogInformation("Checked {PaymentId}: {Verdict}", body.PaymentId, "ok");
    return Results.Ok(new { verdict = "ok", score });
});

app.MapGet("/lab/calls", () => new { calls = Volatile.Read(ref calls) });
app.MapPost("/lab/reset", (Faults faults) =>
{
    Interlocked.Exchange(ref calls, 0);
    faults.Clear();
    return Results.Ok();
});

app.Run();

namespace Lab.Fraud
{
    public record CheckRequest(Guid PaymentId, decimal Amount);
}
