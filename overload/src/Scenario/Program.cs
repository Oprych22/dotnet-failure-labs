using System.Text.Json;
using Lab.Common;
using Lab.Scenario;
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("scenario");
builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddSource(Steps.Source.Name));
// Each call sets its own patience (10 s on a payment, 40 s on no-timeout's held ones); this is only a ceiling.
builder.Services.AddHttpClient("lab", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton(sp => new Steps(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("lab"),
    sp.GetRequiredService<ILogger<Steps>>()));

var app = builder.Build();
app.MapGet("/health", () => "ok");

// Ready when the gateway, Payments and Fraud answer /health and Toxiproxy has its `fraud` proxy. compose's
// healthcheck asks this, so `up --wait` means a step can run. Asked every few seconds: its calls are kept out of the
// traces.
app.MapGet("/ready", async (IHttpClientFactory factory) =>
{
    using var quiet = SuppressInstrumentationScope.Begin();
    var http = factory.CreateClient("lab");
    var waiting = new List<string>();
    foreach (var url in new[] { Steps.Gateway, Steps.Payments, Steps.Fraud }.Select(s => $"{s}/health"))
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await http.GetAsync(url, cts.Token);
            if (!response.IsSuccessStatusCode)
                waiting.Add(url);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            waiting.Add(url);
        }
    }
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var proxies = await http.GetFromJsonAsync<JsonElement>($"{Steps.Toxiproxy}/proxies", cts.Token);
        if (!proxies.TryGetProperty(Steps.FraudProxy, out _))
            waiting.Add($"toxiproxy proxy {Steps.FraudProxy}");
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
    {
        waiting.Add($"{Steps.Toxiproxy}/proxies");
    }
    return waiting.Count == 0 ? Results.Ok(new { ready = true }) : Results.Json(new { ready = false, waiting }, statusCode: 503);
});

app.MapGet("/last-step", (Steps steps) => Results.Ok(new { at = steps.LastStep }));

app.MapPost("/steps/{id}", async (string id, Steps steps) =>
    Steps.Ids.Contains(id)
        ? Results.Ok(await steps.Run(id))
        : Results.Json(new { error = $"no step {id}" }, statusCode: 404));

app.Run();
