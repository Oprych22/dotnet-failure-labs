using System.Diagnostics;
using System.Net;
using Xunit.Abstractions;

namespace Lab.Tests;

/// The breaker, standard and bulkhead pipelines against the real Fraud through the real Toxiproxy.
[Collection("toxiproxy")]
public class PipelineTests(ITestOutputHelper output) : PaymentsHost
{
    async Task<string> State(string pipeline) =>
        (await Json(await PaymentsClient.GetAsync("/lab/breaker"))).GetProperty(pipeline).GetString()!;

    async Task<(HttpResponseMessage Answer, TimeSpan Took)> Timed(Task<HttpResponseMessage> call)
    {
        var clock = Stopwatch.StartNew();
        var answer = await call;
        return (answer, clock.Elapsed);
    }

    /// Fraud refuses every call; five payments through `breaker` reach it and open the breaker.
    async Task OpenTheBreaker()
    {
        await FraudFails("true");
        for (var i = 0; i < 5; i++)
            await Refused(await Pay(500, "breaker"), "fraud-error");
    }

    [Fact]
    public async Task Breakers_start_closed()
    {
        Assert.Equal("closed", await State("breaker"));
        Assert.Equal("closed", await State("standard"));
    }

    [Fact]
    public async Task Breaker_opens_on_the_fifth_failure()
    {
        await OpenTheBreaker();
        var (sixth, took) = await Timed(Pay(500, "breaker"));
        await Refused(sixth, "circuit-open");
        Assert.True(took < TimeSpan.FromMilliseconds(100), $"took {took}");
        Assert.Equal(5, await FraudCalls());
        Assert.Equal("open", await State("breaker"));
        Assert.Equal("closed", await State("standard")); // per pipeline: the other breaker saw nothing
    }

    [Fact]
    public async Task Breaker_trial_call_closes_it()
    {
        await OpenTheBreaker();
        await FraudFails("false");
        var opened = Stopwatch.StartNew();

        // What State reads during the 5 s break and just after it, before any call. The README records it.
        var readings = new List<(TimeSpan At, string State)>();
        foreach (var at in new[] { 0.0, 2.5, 4.75, 5.25 })
        {
            var wait = TimeSpan.FromSeconds(at) - opened.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            readings.Add((opened.Elapsed, await State("breaker")));
        }
        foreach (var (at, state) in readings) output.WriteLine($"{at.TotalSeconds:0.00} s: {state}");
        Assert.All(readings.Take(3), r => Assert.Equal("open", r.State));
        // Polly v8 moves to half-open only when the next call comes; reading the state does not move it.
        Assert.Equal("open", readings[3].State);

        var trial = await Pay(500, "breaker");
        Assert.Equal(HttpStatusCode.Created, trial.StatusCode);
        Assert.Equal(6, await FraudCalls());
        Assert.Equal("closed", await State("breaker"));
    }

    [Fact]
    public async Task Standard_does_not_retry_an_open_circuit()
    {
        await FraudFails("true");

        // First payment: one try and three retries, four failures, under the breaker's minimum of five.
        await Refused(await Pay(500, "standard"), "fraud-error");
        Assert.Equal(4, await FraudCalls());
        Assert.Equal("closed", await State("standard"));

        // Second: its first try is the fifth failure and opens the breaker. The retry after it meets the open
        // circuit and stops there.
        await Refused(await Pay(500, "standard"), "circuit-open");
        Assert.Equal(5, await FraudCalls());
        Assert.Equal("open", await State("standard"));

        // Third: refused by the breaker at once. Retrying BrokenCircuitException would add the retry delays
        // (200 ms, then about 400 and 800, with jitter) before the answer.
        var (third, took) = await Timed(Pay(500, "standard"));
        await Refused(third, "circuit-open");
        Assert.True(took < TimeSpan.FromMilliseconds(100), $"took {took}");
        Assert.Equal(5, await FraudCalls());
        Assert.Equal("closed", await State("breaker"));
    }

    [Fact]
    public async Task Bulkhead_refuses_the_fifth()
    {
        await TestToxiproxy.Latency(Proxy, 500);
        var answers = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => Timed(Pay(500, "bulkhead"))));

        var through = answers.Where(a => a.Answer.StatusCode == HttpStatusCode.Created).ToList();
        var refused = answers.Where(a => a.Answer.StatusCode != HttpStatusCode.Created).ToList();
        Assert.Equal(4, through.Count);
        Assert.Equal(3, refused.Count);
        foreach (var (answer, took) in refused)
        {
            await Refused(answer, "bulkhead-full");
            Assert.True(took < TimeSpan.FromMilliseconds(200), $"took {took}");
        }
        Assert.All(through, a => Assert.True(a.Took >= TimeSpan.FromMilliseconds(500), $"took {a.Took}"));
        Assert.Equal(4, await FraudCalls());
    }

    [Fact]
    public async Task Reset_closes_both_breakers()
    {
        await OpenTheBreaker();
        // `standard` has its own breaker: four failures, then the fifth opens it.
        await Pay(500, "standard");
        await Pay(500, "standard");
        Assert.Equal("open", await State("breaker"));
        Assert.Equal("open", await State("standard"));

        await FraudFails("false");
        var reset = await PaymentsClient.PostAsync("/lab/reset", null);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal("closed", await State("breaker"));
        Assert.Equal("closed", await State("standard"));

        // Closed for real: the next payment reaches Fraud and gets through.
        Assert.Equal(HttpStatusCode.Created, (await Pay(500, "breaker")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Pay(500, "standard")).StatusCode);
    }
}
