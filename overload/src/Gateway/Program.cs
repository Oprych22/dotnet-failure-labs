using Lab.Common;
using Lab.Gateway;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("gateway");
builder.Services.AddSingleton<RateLimits>();

var paymentsUrl = builder.Configuration["Payments:Url"] ?? "http://payments:8080";
builder.Services.AddReverseProxy().LoadFromMemory(
    [new RouteConfig { RouteId = "payments", ClusterId = "payments", Match = new RouteMatch { Path = "/payments/{**rest}" } },
     new RouteConfig { RouteId = "payments-root", ClusterId = "payments", Match = new RouteMatch { Path = "/payments" } }],
    [new ClusterConfig
    {
        ClusterId = "payments",
        Destinations = new Dictionary<string, DestinationConfig> { ["d1"] = new() { Address = paymentsUrl } },
    }]);

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapPost("/lab/reset", (RateLimits limits) =>
{
    limits.Reset();
    return Results.Ok();
});

// Before YARP: every other path needs a known API key and a token from that key's bucket.
app.Use(async (http, next) =>
{
    var path = http.Request.Path;
    if (path == "/health" || path.StartsWithSegments("/lab"))
    {
        await next();
        return;
    }

    var key = http.Request.Headers["X-Api-Key"].ToString();
    if (!Plans.ByKey.TryGetValue(key, out var plan))
    {
        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await http.Response.WriteAsJsonAsync(new { error = "unknown API key" });
        return;
    }

    if (!http.RequestServices.GetRequiredService<RateLimits>().TryAcquire(key, out var retryAfter))
    {
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RateLimit")
            .LogWarning("Rate limited {Key} ({Plan})", key, plan.Name);
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = retryAfter.ToString();
        await http.Response.WriteAsJsonAsync(new { error = "rate limited", plan = plan.Name });
        return;
    }
    await next();
});

app.MapReverseProxy();
app.Run();
