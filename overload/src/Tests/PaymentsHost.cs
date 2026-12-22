using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

/// Payments on a TestServer, calling the real Fraud app on Kestrel through a Toxiproxy proxy, made fresh for each
/// test. Test classes that use it go in the "toxiproxy" collection: Toxiproxy's reset is global.
public abstract class PaymentsHost : IAsyncLifetime
{
    protected const string Proxy = "payments-fraud";
    WebApplicationFactory<Lab.Fraud.Entry> _fraudApp = null!;
    WebApplicationFactory<Lab.Payments.Entry> _paymentsApp = null!;
    protected HttpClient FraudClient = null!;
    protected HttpClient PaymentsClient = null!;

    public async Task InitializeAsync()
    {
        await TestToxiproxy.Reset();
        _fraudApp = new WebApplicationFactory<Lab.Fraud.Entry>();
        _fraudApp.UseKestrel(o => o.ListenAnyIP(0));
        _fraudApp.StartServer();
        var address = _fraudApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        FraudClient = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        var proxyUrl = await TestToxiproxy.Proxy(Proxy, port);
        _paymentsApp = new WebApplicationFactory<Lab.Payments.Entry>().WithWebHostBuilder(b => b.UseSetting("Fraud:Url", proxyUrl));
        PaymentsClient = _paymentsApp.CreateClient();
        PaymentsClient.Timeout = TimeSpan.FromSeconds(60);
    }

    public async Task DisposeAsync()
    {
        await TestToxiproxy.Reset();
        PaymentsClient.Dispose();
        FraudClient.Dispose();
        await _paymentsApp.DisposeAsync();
        await _fraudApp.DisposeAsync();
    }

    protected Task<HttpResponseMessage> Pay(decimal amount, string? pipeline, CancellationToken ct = default) =>
        Send(JsonSerializer.Serialize(new { amount, currency = "GBP", payee = "acme" }), pipeline, ct);

    protected Task<HttpResponseMessage> Send(string body, string? pipeline, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (pipeline is not null) request.Headers.Add("Lab-Pipeline", pipeline);
        return PaymentsClient.SendAsync(request, ct);
    }

    protected static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    protected async Task<int> FraudCalls() =>
        (await Json(await FraudClient.GetAsync("/lab/calls"))).GetProperty("calls").GetInt32();

    protected async Task<int> InFlight() =>
        (await Json(await PaymentsClient.GetAsync("/lab/inflight"))).GetProperty("inflight").GetInt32();

    protected Task FraudFails(string value) =>
        FraudClient.PostAsync("/lab/faults", new StringContent($"{{\"fail\":{value}}}", Encoding.UTF8, "application/json"));

    protected static async Task WaitFor(Func<Task<bool>> done, TimeSpan deadline)
    {
        var clock = Stopwatch.StartNew();
        while (!await done())
        {
            if (clock.Elapsed > deadline) throw new TimeoutException($"not done after {deadline}");
            await Task.Delay(50);
        }
    }

    protected static async Task Refused(HttpResponseMessage r, string reason)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal(reason, (await Json(r)).GetProperty("reason").GetString());
        Assert.Equal("1", r.Headers.GetValues("Retry-After").Single());
    }
}
