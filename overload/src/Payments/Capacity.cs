using System.Threading.RateLimiting;

namespace Lab.Payments;

/// How many requests hold a permit now (`GET /lab/inflight`).
public sealed class InFlight
{
    int _now;
    public int Now => Volatile.Read(ref _now);
    public void Enter() => Interlocked.Increment(ref _now);
    public void Leave() => Interlocked.Decrement(ref _now);
}

/// Payments' capacity: 10 requests at a time, no queue. The 11th is turned away at the door with a 503 at once,
/// whatever it is for. `/health` and `/lab/*` do not need a permit.
public static class Capacity
{
    public const int Permits = 10;
    public const int Queue = 0;

    public static IServiceCollection AddCapacity(this IServiceCollection s) => s
        .AddSingleton<InFlight>()
        .AddSingleton(new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = Permits, QueueLimit = Queue }));

    public static WebApplication UseCapacity(this WebApplication app)
    {
        var limiter = app.Services.GetRequiredService<ConcurrencyLimiter>();
        var inFlight = app.Services.GetRequiredService<InFlight>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Capacity");
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path == "/health" || path.StartsWithSegments("/lab"))
            {
                await next();
                return;
            }
            using var permit = limiter.AttemptAcquire();
            if (!permit.IsAcquired)
            {
                log.LogWarning("Turned away: capacity full ({InFlight} in flight)", inFlight.Now);
                context.Response.Headers.RetryAfter = "1";
                await Results.Json(new { error = "too busy", reason = "capacity" }, statusCode: 503).ExecuteAsync(context);
                return;
            }
            // The permit is held until the request ends, however it ends: answered, failed or given up by the client.
            inFlight.Enter();
            try { await next(); }
            finally { inFlight.Leave(); }
        });
        return app;
    }
}
