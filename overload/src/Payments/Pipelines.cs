using System.Threading.RateLimiting;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.RateLimiting;

namespace Lab.Payments;

/// One named HttpClient to Fraud per pipeline; the `Lab-Pipeline` header picks one. A real service has one pipeline:
/// the lab keeps several side by side to compare them. HttpClient's own timeout (100 s by default) is switched off,
/// so the pipeline alone sets the limits.
public static class Pipelines
{
    public static readonly string[] Names = ["none", "timeout", "retry", "breaker", "standard", "bulkhead"];

    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(1);
    public const int Retries = 3;
    public static readonly TimeSpan RetryFirstDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan RetryTotalTimeout = TimeSpan.FromSeconds(5);
    public const double BreakerFailureRatio = 0.5;
    public const int BreakerMinimumThroughput = 5;
    public static readonly TimeSpan BreakerSampling = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan BreakerBreak = TimeSpan.FromSeconds(5);
    public const int BulkheadSize = 4;
    public const int BulkheadQueue = 0;

    public static IServiceCollection AddFraudClients(this IServiceCollection s, Uri fraud)
    {
        s.AddSingleton<Breakers>();

        IHttpClientBuilder Client(string name) => s.AddHttpClient(name, c =>
        {
            c.BaseAddress = fraud;
            c.Timeout = Timeout.InfiniteTimeSpan;
        });

        // none: no timeout, no retry. Waits as long as Fraud takes.
        Client("none");

        // timeout: each call gives up after 1 s.
        Client("timeout").AddResilienceHandler("timeout", (p, context) =>
        {
            var log = Log(context);
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = AttemptTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
        });

        // retry: up to 3 retries on 5xx, 408, 429, a refused connection or an attempt timeout (Polly's default
        // rule), exponential from 200 ms with jitter, each attempt timed out at 1 s, all of it inside 5 s.
        Client("retry").AddResilienceHandler("retry", (p, context) =>
        {
            var log = Log(context);
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = RetryTotalTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
            p.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = Retries,
                BackoffType = DelayBackoffType.Exponential,
                Delay = RetryFirstDelay,
                UseJitter = true,
                OnRetry = args =>
                {
                    log.LogWarning("Retry {Attempt} after {Delay} ms: {Outcome}", args.AttemptNumber + 1,
                        (int)args.RetryDelay.TotalMilliseconds, Describe(args.Outcome));
                    return default;
                },
            });
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = AttemptTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
        });

        // breaker: after 5 calls in 10 s with half or more failed (5xx, 408, 429, refused, attempt timeout), the
        // breaker opens for 5 s and answers for Fraud. Then one trial call: success closes it, failure opens it again.
        Client("breaker").AddResilienceHandler("breaker", (p, context) =>
        {
            var log = Log(context);
            p.AddCircuitBreaker(Breaker("breaker", context, log));
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = AttemptTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
        });

        // standard: what AddStandardResilienceHandler builds, in its order, by hand so every setting shows: total
        // timeout 5 s, retry (as `retry`), its own breaker (as `breaker`), attempt timeout 1 s. The retry keeps
        // Polly's default rule, which does not retry BrokenCircuitException: once the breaker opens, a payment
        // fails at once, unretried.
        Client("standard").AddResilienceHandler("standard", (p, context) =>
        {
            var log = Log(context);
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = RetryTotalTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
            p.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = Retries,
                BackoffType = DelayBackoffType.Exponential,
                Delay = RetryFirstDelay,
                UseJitter = true,
                OnRetry = args =>
                {
                    log.LogWarning("Retry {Attempt} after {Delay} ms: {Outcome}", args.AttemptNumber + 1,
                        (int)args.RetryDelay.TotalMilliseconds, Describe(args.Outcome));
                    return default;
                },
            });
            p.AddCircuitBreaker(Breaker("standard", context, log));
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = AttemptTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
        });

        // bulkhead: at most 4 Fraud calls at once, none queued; a fifth is refused at once. Each call timed out at 1 s.
        Client("bulkhead").AddResilienceHandler("bulkhead", (p, context) =>
        {
            var log = Log(context);
            p.AddRateLimiter(new RateLimiterStrategyOptions
            {
                DefaultRateLimiterOptions = new ConcurrencyLimiterOptions { PermitLimit = BulkheadSize, QueueLimit = BulkheadQueue },
                OnRejected = _ => { log.LogWarning("Bulkhead full: refused"); return default; },
            });
            p.AddTimeout(new HttpTimeoutStrategyOptions
            {
                Timeout = AttemptTimeout,
                OnTimeout = args => { log.LogWarning("Fraud call timed out after {Timeout}", args.Timeout); return default; },
            });
        });

        return s;
    }

    /// The breaker settings `breaker` and `standard` share. Each has its own state, held in Breakers so the lab can
    /// read and close it.
    static HttpCircuitBreakerStrategyOptions Breaker(string name, ResilienceHandlerContext context, ILogger log)
    {
        var breakers = context.ServiceProvider.GetRequiredService<Breakers>();
        return new HttpCircuitBreakerStrategyOptions
        {
            FailureRatio = BreakerFailureRatio,
            MinimumThroughput = BreakerMinimumThroughput,
            SamplingDuration = BreakerSampling,
            BreakDuration = BreakerBreak,
            StateProvider = breakers.StateProvider(name),
            ManualControl = breakers.ManualControl(name),
            OnOpened = args => { log.LogWarning("Breaker {Name} opened for {Break} s", name, args.BreakDuration.TotalSeconds); return default; },
            OnHalfOpened = _ => { log.LogInformation("Breaker {Name} half-open", name); return default; },
            OnClosed = _ => { log.LogInformation("Breaker {Name} closed", name); return default; },
        };
    }

    static ILogger Log(ResilienceHandlerContext context) =>
        context.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Pipelines");

    /// What an attempt came back with, for the log: a status code or the exception's name.
    static string Describe(Outcome<HttpResponseMessage> outcome) =>
        outcome.Exception is { } e ? e.GetType().Name : $"{(int)outcome.Result!.StatusCode}";
}
