using Amazon.SQS;
using Lab.Common;
using Lab.Scenario;
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("scenario");
builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddSource(Steps.Source.Name));
// Each call sets its own patience (the client's 1.5 s on POST /payments); this is only a ceiling.
builder.Services.AddHttpClient("lab", c => c.Timeout = TimeSpan.FromSeconds(30));
// ElasticMQ: Sqs:Url (default http://elasticmq:9324), dummy credentials (see Common/Sqs.cs).
builder.Services.AddSingleton<IAmazonSQS>(_ => Sqs.Client(builder.Configuration["Sqs:Url"] ?? Sqs.DefaultUrl));
builder.Services.AddSingleton(sp => new Steps(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("lab"),
    sp.GetRequiredService<IAmazonSQS>(),
    sp.GetRequiredService<ILogger<Steps>>()));

var app = builder.Build();
app.MapGet("/health", () => "ok");

// Ready when every service answers /health and ElasticMQ knows both queues. compose's healthcheck asks this, so
// `up --wait` returning means a step can run. Asked every few seconds: its calls are kept out of the traces.
app.MapGet("/ready", async (IHttpClientFactory factory, IAmazonSQS sqs) =>
{
    using var quiet = SuppressInstrumentationScope.Begin();
    var http = factory.CreateClient("lab");
    var waiting = new List<string>();
    foreach (var url in new[] { Steps.Api, Steps.Relay, Steps.Sender, Steps.Bank }.Select(s => $"{s}/health"))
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
    foreach (var queue in new[] { "payments", "payments-dlq" })
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await sqs.GetQueueUrlAsync(queue, cts.Token);
        }
        catch (Exception)
        {
            waiting.Add($"queue {queue}");
        }
    }
    return waiting.Count == 0 ? Results.Ok(new { ready = true }) : Results.Json(new { ready = false, waiting }, statusCode: 503);
});

app.MapGet("/last-step", (Steps steps) => Results.Ok(new { at = steps.LastStep }));

app.MapPost("/steps/{id}", async (string id, Steps steps) =>
    Steps.Ids.Contains(id)
        ? Results.Ok(await steps.Run(id))
        : Results.Json(new { error = $"no step {id}" }, statusCode: 404));

app.Run();
