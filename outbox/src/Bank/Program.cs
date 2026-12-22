using Lab.Bank;
using Lab.Common;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("bank");
builder.Services.AddSingleton<Faults>();
builder.Services.AddSingleton(_ => TransferStore.FromConfig(builder.Configuration));

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapFaults();
await app.Services.GetRequiredService<TransferStore>().CreateTable();

// How long `slow` waits after the transfer is stored and committed. One place; tests shorten it with config Bank:SlowMs.
var slowMs = app.Configuration.GetValue("Bank:SlowMs", 3000);

app.MapPost("/transfers", async (NewTransfer body, HttpRequest req, TransferStore store, Faults faults, ILogger<Program> log) =>
{
    // failPayee: a name refuses that payee only (the poison step); `true` refuses every payee.
    if (faults.Text("failPayee") is { } refused ? refused == body.Payee : faults.On("failPayee"))
    {
        log.LogWarning("Bank refused a transfer to {Payee} (failPayee)", body.Payee);
        return Results.Json(new { error = "bank refused" }, statusCode: 500);
    }
    var key = req.Headers["Idempotency-Key"].FirstOrDefault();
    if (string.IsNullOrEmpty(key)) key = null;
    var transfer = await store.Add(body, key);
    if (transfer.Replayed)
    {
        log.LogInformation("Replayed transfer {Id} for key {Key}", transfer.Id, key);
        return Results.Ok(transfer);
    }
    log.LogInformation("Transfer {Id} of {Amount} {Currency} to {Payee} for payment {PaymentRef}",
        transfer.Id, transfer.Amount, transfer.Currency, transfer.Payee, transfer.PaymentRef);
    if (faults.TakeOne("slow"))
    {
        log.LogWarning("Transfer {Id} stored; answering after {Ms} ms (slow)", transfer.Id, slowMs);
        await Task.Delay(slowMs);
    }
    return Results.Created($"/transfers/{transfer.Id}", transfer);
});

app.MapGet("/transfers", async ([Microsoft.AspNetCore.Mvc.FromQuery(Name = "payment_ref")] Guid paymentRef, TransferStore store) =>
    Results.Ok(await store.ForPayment(paymentRef)));

app.MapPost("/lab/reset", async (TransferStore store, Faults faults) =>
{
    await store.Reset();
    faults.Clear();
    return Results.Ok();
});

app.Run();
