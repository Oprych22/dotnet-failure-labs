using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Lab.Tests;

/// Payments' door, reasons and the first three pipelines.
[Collection("toxiproxy")]
public class PaymentsTests : PaymentsHost
{
    [Fact]
    public async Task Small_payment_skips_fraud()
    {
        var r = await Pay(50, "timeout");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("not-checked", j.GetProperty("verdict").GetString());
        Assert.Equal(JsonValueKind.Null, j.GetProperty("fraud_ms").ValueKind);
        Assert.Equal(50m, j.GetProperty("amount").GetDecimal());
        Assert.NotEqual(Guid.Empty, j.GetProperty("id").GetGuid());
        Assert.Equal(0, await FraudCalls());
    }

    [Fact]
    public async Task Large_payment_is_checked()
    {
        var r = await Pay(100, "timeout");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("ok", j.GetProperty("verdict").GetString());
        Assert.True(j.GetProperty("fraud_ms").GetDouble() > 0);
        Assert.Equal(1, await FraudCalls());
    }

    [Fact]
    public async Task Timeout_pipeline_gives_up_at_one_second()
    {
        await TestToxiproxy.Latency(Proxy, 30_000);
        var clock = Stopwatch.StartNew();
        var r = await Pay(500, "timeout");
        var took = clock.Elapsed;
        await Refused(r, "timeout");
        Assert.Equal("fraud check failed", (await Json(r)).GetProperty("error").GetString());
        Assert.InRange(took, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task None_pipeline_waits()
    {
        await TestToxiproxy.Latency(Proxy, 1_500);
        var clock = Stopwatch.StartNew();
        var r = await Pay(500, "none");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1.5), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Retry_gets_through_two_failures()
    {
        await FraudFails("2");
        var r = await Pay(500, "retry");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.Equal(3, await FraudCalls());
    }

    [Fact]
    public async Task Retry_gives_up_as_fraud_error()
    {
        await FraudFails("true");
        var r = await Pay(500, "retry");
        await Refused(r, "fraud-error");
        Assert.Equal(4, await FraudCalls());
    }

    [Fact]
    public async Task Disabled_proxy_is_unreachable()
    {
        await TestToxiproxy.Disable(Proxy);
        await Refused(await Pay(500, "timeout"), "unreachable");
    }

    [Fact]
    public async Task Eleventh_request_is_turned_away()
    {
        await TestToxiproxy.Latency(Proxy, 30_000);
        var held = Enumerable.Range(0, 10).Select(_ => Pay(500, "none")).ToList();
        await WaitFor(async () => await InFlight() == 10, TimeSpan.FromSeconds(10));

        var clock = Stopwatch.StartNew();
        var eleventh = await Pay(50, "none");
        var took = clock.Elapsed;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, eleventh.StatusCode);
        var j = await Json(eleventh);
        Assert.Equal("too busy", j.GetProperty("error").GetString());
        Assert.Equal("capacity", j.GetProperty("reason").GetString());
        Assert.Equal("1", eleventh.Headers.GetValues("Retry-After").Single());
        Assert.True(took < TimeSpan.FromMilliseconds(200), $"took {took}");

        await TestToxiproxy.Disable(Proxy);
        foreach (var r in await Task.WhenAll(held).WaitAsync(TimeSpan.FromSeconds(10)))
            await Refused(r, "unreachable");
        await WaitFor(async () => await InFlight() == 0, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Permit_is_released_when_the_client_gives_up()
    {
        await TestToxiproxy.Latency(Proxy, 30_000);
        using var patience = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pay(500, "none", patience.Token));
        await WaitFor(async () => await InFlight() == 0, TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fastest")]
    public async Task Missing_or_unknown_pipeline_is_400(string? pipeline)
    {
        var r = await Pay(500, pipeline);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, await FraudCalls());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"amount\":\"lots\",\"currency\":\"GBP\",\"payee\":\"acme\"}")]
    [InlineData("{\"amount\":0,\"currency\":\"GBP\",\"payee\":\"acme\"}")]
    [InlineData("{\"amount\":500,\"payee\":\"acme\"}")]
    [InlineData("{\"amount\":500,\"currency\":\"GBP\"}")]
    public async Task Bad_body_is_400_and_fraud_not_called(string body)
    {
        var r = await Send(body, "timeout");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, await FraudCalls());
    }

    [Fact]
    public async Task Lab_routes_are_not_behind_the_door()
    {
        await TestToxiproxy.Latency(Proxy, 30_000);
        var held = Enumerable.Range(0, 10).Select(_ => Pay(500, "none")).ToList();
        await WaitFor(async () => await InFlight() == 10, TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await PaymentsClient.GetAsync("/health")).StatusCode);
        await TestToxiproxy.Disable(Proxy);
        await Task.WhenAll(held).WaitAsync(TimeSpan.FromSeconds(10));
        var reset = await Json(await PaymentsClient.PostAsync("/lab/reset", null));
        Assert.Equal(0, reset.GetProperty("inflight").GetInt32());
    }
}
