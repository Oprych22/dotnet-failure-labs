using Microsoft.AspNetCore.Http;
using System.Net;
using System.Text;
using System.Text.Json;
using Lab.Gateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Tests;

/// The gateway on a TestServer in front of a stub upstream that counts the calls it gets.
public class GatewayTests : IAsyncLifetime
{
    int _forwarded;
    string? _pipeline;
    Upstream _up = null!;
    WebApplicationFactory<Entry> _app = null!;
    HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _up = await Upstream.Start(async c =>
        {
            Interlocked.Increment(ref _forwarded);
            _pipeline = c.Request.Headers["Lab-Pipeline"].ToString();
            c.Response.StatusCode = 201;
            await c.Response.WriteAsync("{}");
        });
        _app = new WebApplicationFactory<Entry>()
            .WithWebHostBuilder(b => b.UseSetting("Payments:Url", $"http://localhost:{_up.Port}"));
        _client = _app.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await _up.DisposeAsync();
    }

    Task<HttpResponseMessage> Pay(string? key, string pipeline = "none")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = new StringContent("""{"amount":50,"currency":"GBP","payee":"acme"}""", Encoding.UTF8, "application/json"),
        };
        if (key is not null) request.Headers.Add("X-Api-Key", key);
        request.Headers.Add("Lab-Pipeline", pipeline);
        return _client.SendAsync(request);
    }

    static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Trial_key_gets_five_then_429()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Pay("noisy-trial")));
        // The bucket refills on its own timer, so a burst that crosses a tick gets one more: 5 or 6.
        Assert.InRange(answers.Count(a => a.StatusCode == HttpStatusCode.Created), 5, 6);
        Assert.InRange(_forwarded, 5, 6);
        var refused = answers.Where(a => a.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        Assert.Equal(20 - _forwarded, refused.Count);
        foreach (var r in refused)
        {
            Assert.True(int.Parse(r.Headers.GetValues("Retry-After").Single()) >= 1);
            var body = await Json(r);
            Assert.Equal("rate limited", body.GetProperty("error").GetString());
            Assert.Equal("trial", body.GetProperty("plan").GetString());
        }
    }

    [Fact]
    public async Task Keys_have_their_own_buckets()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Pay("noisy-trial")));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Pay("noisy-trial")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Pay("quiet-trial")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Pay("quiet-trial")).StatusCode);
    }

    [Fact]
    public async Task Bucket_refills()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Pay("noisy-trial")));
        var wait = answers.Where(a => a.StatusCode == HttpStatusCode.TooManyRequests)
            .Max(a => int.Parse(a.Headers.GetValues("Retry-After").Single()));
        var before = _forwarded;
        await Task.Delay(TimeSpan.FromSeconds(wait) + TimeSpan.FromMilliseconds(100));
        Assert.Equal(HttpStatusCode.Created, (await Pay("noisy-trial")).StatusCode);
        Assert.Equal(before + 1, _forwarded);
    }

    [Fact]
    public async Task Standard_plan_passes_thirty()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Pay("acme")));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.Created, a.StatusCode));
        Assert.Equal(30, _forwarded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("nobody")]
    public async Task No_or_unknown_key_is_401_and_not_forwarded(string? key)
    {
        var r = await Pay(key);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("unknown API key", (await Json(r)).GetProperty("error").GetString());
        Assert.Equal(0, _forwarded);
    }

    [Fact]
    public async Task Reset_fills_the_buckets()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Pay("noisy-trial")));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Pay("noisy-trial")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/lab/reset", null)).StatusCode);
        var again = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Pay("noisy-trial")));
        Assert.All(again, a => Assert.Equal(HttpStatusCode.Created, a.StatusCode));
    }

    [Fact]
    public async Task Lab_pipeline_header_reaches_payments()
    {
        await Pay("acme", "retry");
        Assert.Equal("retry", _pipeline);
    }

    [Fact]
    public async Task Health_and_lab_routes_are_not_limited_or_keyed()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/lab/reset", null)).StatusCode);
    }
}
