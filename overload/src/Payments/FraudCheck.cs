using System.Diagnostics;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Lab.Payments;

public record FraudOutcome(bool Ok, string? Reason, double Ms);

/// Calls Fraud's `POST /check` through the named pipeline and says why it failed, if it did.
public sealed class FraudCheck(IHttpClientFactory clients)
{
    public async Task<FraudOutcome> Run(string pipeline, Guid id, decimal amount, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        string? reason;
        try
        {
            // ct is the request's RequestAborted: a client that gives up stops the Fraud call too.
            using var answer = await clients.CreateClient(pipeline).PostAsJsonAsync("/check", new { paymentId = id, amount }, ct);
            reason = ReasonFor(answer, null);
        }
        catch (Exception e) when (ReasonFor(null, e) is { } r)
        {
            reason = r;
        }
        return new FraudOutcome(reason is null, reason, clock.Elapsed.TotalMilliseconds);
    }

    /// Every failure reason comes from here: null when Fraud said yes, otherwise what refused the payment.
    /// Anything else (the client giving up) is not a reason and goes on up.
    static string? ReasonFor(HttpResponseMessage? answer, Exception? error) => error switch
    {
        null when answer!.IsSuccessStatusCode => null,
        null => "fraud-error",                              // Fraud answered, not 2xx (after any retries)
        TimeoutRejectedException => "timeout",              // a Polly timeout gave up
        BrokenCircuitException => "circuit-open",           // the breaker answered for Fraud
        RateLimiterRejectedException => "bulkhead-full",    // no Fraud call slot free
        HttpRequestException { StatusCode: null } => "unreachable", // refused, or the connection ended
        _ => null,
    };
}
