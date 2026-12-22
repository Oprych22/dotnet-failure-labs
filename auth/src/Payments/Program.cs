using System.Security.Claims;
using Lab.Common;
using Lab.Payments;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("payments");
builder.Services.AddLabJwt("payments-api");
builder.Services.AddSingleton<IPaymentStore>(_ => PgPaymentStore.FromEnvironment());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => "ok");
if (app.Services.GetRequiredService<IPaymentStore>() is PgPaymentStore pg)
    await pg.CreateTable();

// Who created the payment, and for which company, comes from the token. The body only says how much.
app.MapPost("/payments", async (NewPayment body, ClaimsPrincipal user, IPaymentStore store, ILogger<Program> log) =>
{
    if (body.Amount <= 0 || string.IsNullOrWhiteSpace(body.Currency))
        return Results.BadRequest(new { error = "amount must be above 0 and currency set" });
    var org = user.FindFirstValue("org");
    var sub = user.FindFirstValue("sub");
    if (string.IsNullOrEmpty(org) || string.IsNullOrEmpty(sub))
    {
        // Fail closed: a token that does not say who and which company creates nothing.
        var missing = string.IsNullOrEmpty(org) ? "org" : "sub";
        log.LogWarning("403 at payments: the token has no {Missing}", missing);
        return Results.Json(new { error = $"the token has no {missing}" }, statusCode: 403);
    }
    var payment = new Payment(Guid.NewGuid(), body.Amount, body.Currency, Org: org, CreatedBy: sub);
    await store.Add(payment);
    log.LogInformation("Payment {Id} of {Amount} {Currency} created by {CreatedBy} for {Org}",
        payment.Id, payment.Amount, payment.Currency, payment.CreatedBy, payment.Org);
    return Results.Created($"/payments/{payment.Id}", payment);
}).RequireAuthorization();

// Any signed-in caller may read a payment: Approvals reads it with the user's token and decides about the company.
app.MapGet("/payments/{id:guid}", async (Guid id, IPaymentStore store) =>
    await store.Find(id) is { } payment ? Results.Ok(payment) : Results.NotFound()).RequireAuthorization();

app.Run();

record NewPayment(decimal Amount, string Currency);
