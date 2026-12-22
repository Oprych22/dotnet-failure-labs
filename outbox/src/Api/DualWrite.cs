using Amazon.SQS.Model;
using Lab.Common;

namespace Lab.Api;

public static class DualWrite
{
    /// `POST /payments/dual-write` (lab only): the naive way. Save the payment and commit; then publish straight to SQS.
    /// If the publish fails the payment stays saved and nothing will ever send it.
    public static void Map(WebApplication app) =>
        app.MapPost("/payments/dual-write", async (NewPayment? body, PaymentStore payments, Faults faults, IConfiguration config, ILogger<Program> log) =>
        {
            if (NewPayment.Check(body) is { } problem) return Results.Json(new { error = problem }, statusCode: 400);
            var p = new Payment(Guid.NewGuid(), "accepted", body!.Amount!.Value, body.Currency!.ToUpperInvariant(), body.Payee!);
            await payments.CreateOnly(p);
            log.LogInformation("Saved payment {Id} and committed; publishing it next", p.Id);
            try
            {
                // publishFails: the same call, to an address where nothing listens (connection refused), no retries.
                using var sqs = faults.On("publishFails")
                    ? Sqs.Client(Sqs.DeadUrl, maxErrorRetry: 0)
                    : Sqs.Client(config["Sqs:Url"] ?? Sqs.DefaultUrl);
                var queue = (await sqs.GetQueueUrlAsync(config["Sqs:Queue"] ?? "payments")).QueueUrl;
                await sqs.SendMessageAsync(new SendMessageRequest { QueueUrl = queue, MessageBody = PaymentStore.BodyJson(p) });
            }
            catch (Exception e)
            {
                log.LogError("Payment {Id} is saved but publishing it failed: {Message}", p.Id, e.Message);
                return Results.Json(new { error = $"saved the payment, could not publish it: {e.Message}" }, statusCode: 500);
            }
            log.LogInformation("Published payment {Id}", p.Id);
            return Results.Json(new { id = p.Id, status = p.Status, amount = p.Amount, currency = p.Currency, payee = p.Payee },
                statusCode: 201);
        });
}
