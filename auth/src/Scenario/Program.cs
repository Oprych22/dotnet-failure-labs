using Lab.Common;
using Lab.Scenario;
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("scenario");
builder.Services.AddOpenTelemetry().WithTracing(t => t.AddSource(Steps.Source.Name));
builder.Services.AddHttpClient("lab", c => c.Timeout = TimeSpan.FromSeconds(10));
// The browser and the thief each keep their own cookies and follow no redirect: the page shows every hop.
foreach (var who in new[] { "browser", "thief" })
{
    var jar = new System.Net.CookieContainer();
    builder.Services.AddKeyedSingleton(who, jar);
    builder.Services.AddHttpClient(who, c => c.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = true, CookieContainer = jar,
            // Your browser reaches Keycloak at localhost:8117. In this container that is the container itself, so connect
            // to the keycloak service instead; the URL and the Host header stay as a browser would send them.
            ConnectCallback = async (context, cancel) =>
            {
                var to = context.DnsEndPoint is { Host: "localhost", Port: 8117 }
                    ? new System.Net.DnsEndPoint("keycloak", 8080)
                    : context.DnsEndPoint;
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,
                    System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(to, cancel);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        });
}
builder.Services.AddSingleton(_ => Secrets.FromEnvironment());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new Steps(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("lab"),
    new BrowserClients(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("browser"),
        sp.GetRequiredKeyedService<System.Net.CookieContainer>("browser"),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("thief"),
        sp.GetRequiredKeyedService<System.Net.CookieContainer>("thief")),
    sp.GetRequiredService<Secrets>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Steps>>()));

var app = builder.Build();
app.MapGet("/health", () => "ok");

// Ready when Keycloak's realm and every service answer. compose's healthcheck asks this, so `up --wait` returning
// means a step can run. Asked every few seconds: its calls are kept out of the traces.
app.MapGet("/ready", async (IHttpClientFactory factory) =>
{
    using var quiet = SuppressInstrumentationScope.Begin();
    var http = factory.CreateClient("lab");
    string[] urls =
    [
        $"{Steps.Keycloak}/realms/lab", $"{Steps.Gateway}/health", $"{Steps.Payments}/health",
        $"{Steps.ApprovalsUrl}/health", $"{Steps.Ledger}/health", $"{Browser.BffUrl}/health",
    ];
    var waiting = new List<string>();
    foreach (var url in urls)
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
    return waiting.Count == 0 ? Results.Ok(new { ready = true }) : Results.Json(new { ready = false, waiting }, statusCode: 503);
});

app.MapGet("/last-step", (Steps steps) => Results.Ok(new { at = steps.LastStep }));

app.MapPost("/steps/{id}", async (string id, Steps steps) =>
    Steps.Ids.Contains(id)
        ? Results.Ok(await steps.Run(id))
        : Results.Json(new { error = $"no step {id}" }, statusCode: 404));

app.Run();
