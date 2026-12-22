using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Lab.Gateway;

/// A plan's token bucket: it starts full at `Tokens`, and `PerSecond` tokens come back each second. No queue.
public sealed record Plan(string Name, int Tokens, int PerSecond);

public static class Plans
{
    public static readonly Plan Standard = new("standard", Tokens: 100, PerSecond: 100);
    public static readonly Plan Trial = new("trial", Tokens: 5, PerSecond: 1);

    public static readonly IReadOnlyDictionary<string, Plan> ByKey = new Dictionary<string, Plan>
    {
        ["acme"] = Standard,
        ["noisy-trial"] = Trial,
        ["quiet-trial"] = Trial,
    };
}

/// One token bucket per API key, made when the key is first seen. The bucket refills on a timer that starts with
/// the bucket, not with a burst, so a burst can cross a refill and get one token more than the plan's size.
public sealed class RateLimits
{
    PartitionedRateLimiter<string> _limiter = Create();

    static PartitionedRateLimiter<string> Create() =>
        PartitionedRateLimiter.Create<string, string>(key =>
        {
            var plan = Plans.ByKey[key];
            return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = plan.Tokens,
                TokensPerPeriod = plan.PerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                AutoReplenishment = true,
                QueueLimit = 0,
            });
        });

    /// Takes a token for the key. When refused, `retryAfter` is whole seconds until one is back, at least 1.
    public bool TryAcquire(string key, out int retryAfter)
    {
        using var lease = _limiter.AttemptAcquire(key);
        retryAfter = 0;
        if (lease.IsAcquired) return true;
        var plan = Plans.ByKey[key];
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var after))
            retryAfter = (int)Math.Ceiling(after.TotalSeconds);
        else
            retryAfter = (int)Math.Ceiling(1.0 / plan.PerSecond);
        retryAfter = Math.Max(1, retryAfter);
        return false;
    }

    /// Full buckets for every key: the old limiter (and its timers) is dropped.
    public void Reset() => Interlocked.Exchange(ref _limiter, Create()).Dispose();
}
