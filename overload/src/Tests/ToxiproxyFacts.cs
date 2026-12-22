using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Lab.Tests;

/// What the page may claim about Toxiproxy, checked against the real thing.
[Collection("toxiproxy")]
public class ToxiproxyFacts : IAsyncLifetime
{
    public Task InitializeAsync() => TestToxiproxy.Reset();
    public Task DisposeAsync() => TestToxiproxy.Reset();

    static Task Ok(HttpContext c) => c.Response.WriteAsync("ok");

    [Fact]
    public async Task Latency_holds_the_answer()
    {
        var seen = new TaskCompletionSource<TimeSpan>();
        var clock = Stopwatch.StartNew();
        await using var up = await Upstream.Start(c => { seen.TrySetResult(clock.Elapsed); return Ok(c); });
        var url = await TestToxiproxy.Proxy("held", up.Port);
        await TestToxiproxy.Latency("held", 500);

        using var http = new HttpClient();
        clock.Restart();
        var answer = await http.GetStringAsync(url);
        var took = clock.Elapsed;

        Assert.Equal("ok", answer);
        Assert.True(took >= TimeSpan.FromMilliseconds(500), $"took {took}");
        Assert.True(await seen.Task < TimeSpan.FromMilliseconds(400), "the upstream should see the call at once");
    }

    [Fact]
    public async Task Toxic_added_later_reaches_a_pooled_connection()
    {
        await using var up = await Upstream.Start(Ok);
        var url = await TestToxiproxy.Proxy("pooled", up.Port);

        using var http = new HttpClient();
        await http.GetStringAsync(url);
        await TestToxiproxy.Latency("pooled", 500);
        var clock = Stopwatch.StartNew();
        await http.GetStringAsync(url);

        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(500), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Disable_refuses_new_calls()
    {
        await using var up = await Upstream.Start(Ok);
        var url = await TestToxiproxy.Proxy("refused", up.Port);
        await TestToxiproxy.Disable("refused");

        using var http = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync(url));
    }

    [Fact]
    public async Task Disable_ends_calls_in_flight()
    {
        var reached = new TaskCompletionSource();
        await using var up = await Upstream.Start(c => { reached.TrySetResult(); return Ok(c); });
        var url = await TestToxiproxy.Proxy("inflight", up.Port);
        await TestToxiproxy.Latency("inflight", 30_000);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        var call = http.GetStringAsync(url);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clock = Stopwatch.StartNew();
        await TestToxiproxy.Disable("inflight");

        await Assert.ThrowsAsync<HttpRequestException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"failed after {clock.Elapsed}");
    }

    [Fact]
    public async Task Reset_enables_and_clears_toxics()
    {
        await using var up = await Upstream.Start(Ok);
        var url = await TestToxiproxy.Proxy("reset", up.Port);
        await TestToxiproxy.Latency("reset", 5_000);
        await TestToxiproxy.Disable("reset");

        await TestToxiproxy.Reset();

        using var http = new HttpClient();
        var clock = Stopwatch.StartNew();
        Assert.Equal("ok", await http.GetStringAsync(url));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
    }
}
