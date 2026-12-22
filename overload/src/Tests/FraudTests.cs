using System.Net;
using System.Text.Json;
using Lab.Fraud;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Tests;

public class FraudTests
{
    static Task<HttpResponseMessage> Check(HttpClient c) =>
        c.PostAsJsonAsync("/check", new { paymentId = Guid.NewGuid(), amount = 25.5m });

    static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    static async Task<int> Calls(HttpClient c) =>
        (await Json(await c.GetAsync("/lab/calls"))).GetProperty("calls").GetInt32();

    static Task<HttpResponseMessage> SetFail(HttpClient c, string json) =>
        c.PostAsync("/lab/faults", new StringContent($"{{\"fail\":{json}}}", System.Text.Encoding.UTF8, "application/json"));

    [Fact]
    public async Task Check_is_ok_and_counted()
    {
        await using var app = new WebApplicationFactory<Entry>();
        var c = app.CreateClient();
        var r = await Check(c);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("ok", j.GetProperty("verdict").GetString());
        Assert.InRange(j.GetProperty("score").GetInt32(), 0, 100);
        Assert.Equal(1, await Calls(c));
    }

    [Fact]
    public async Task Fail_two_refuses_two_then_ok()
    {
        await using var app = new WebApplicationFactory<Entry>();
        var c = app.CreateClient();
        await SetFail(c, "2");
        var first = await Check(c);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal("overloaded", (await Json(first)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Check(c)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Check(c)).StatusCode);
        Assert.Equal(3, await Calls(c));
    }

    [Fact]
    public async Task Fail_true_refuses_every_call()
    {
        await using var app = new WebApplicationFactory<Entry>();
        var c = app.CreateClient();
        await SetFail(c, "true");
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Check(c)).StatusCode);
        Assert.Equal(4, await Calls(c));
    }

    [Fact]
    public async Task Reset_zeroes_count_and_clears_faults()
    {
        await using var app = new WebApplicationFactory<Entry>();
        var c = app.CreateClient();
        await SetFail(c, "true");
        await Check(c);
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/lab/reset", null)).StatusCode);
        Assert.Equal(0, await Calls(c));
        Assert.Equal(HttpStatusCode.OK, (await Check(c)).StatusCode);
    }
}
