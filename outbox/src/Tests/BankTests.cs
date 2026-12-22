using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Lab.Bank;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Tests;

public class BankTests
{
    const int SlowMs = 800;

    static async Task<WebApplicationFactory<Entry>> Start() =>
        new WebApplicationFactory<Entry>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Db", TestDb.NewDatabase().GetAwaiter().GetResult());
            b.UseSetting("Bank:SlowMs", SlowMs.ToString());
        });

    static object Body(Guid pr) => new { paymentRef = pr, amount = 10.5m, currency = "GBP", payee = "acme" };

    static Task<HttpResponseMessage> Post(HttpClient c, Guid pr, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(Body(pr)) };
        if (key is not null) req.Headers.Add("Idempotency-Key", key);
        return c.SendAsync(req);
    }

    static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task New_transfer_is_201()
    {
        await using var app = await Start();
        var pr = Guid.NewGuid();
        var r = await Post(app.CreateClient(), pr);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        Assert.False(j.GetProperty("replayed").GetBoolean());
        Assert.Equal(pr, j.GetProperty("paymentRef").GetGuid());
        Assert.Equal("acme", j.GetProperty("payee").GetString());
    }

    [Fact]
    public async Task Same_key_replays_the_first_transfer()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        var pr = Guid.NewGuid();
        var first = await Json(await Post(c, pr, "k1"));
        var second = await Post(c, pr, "k1");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var j = await Json(second);
        Assert.Equal(first.GetProperty("id").GetGuid(), j.GetProperty("id").GetGuid());
        Assert.True(j.GetProperty("replayed").GetBoolean());
        var rows = await Json(await c.GetAsync($"/transfers?payment_ref={pr}"));
        Assert.Equal(1, rows.GetArrayLength());
    }

    [Fact]
    public async Task No_key_twice_makes_two_transfers()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        var pr = Guid.NewGuid();
        await Post(c, pr);
        await Post(c, pr);
        var rows = await Json(await c.GetAsync($"/transfers?payment_ref={pr}"));
        Assert.Equal(2, rows.GetArrayLength());
    }

    [Fact]
    public async Task Two_racing_calls_with_one_key_make_one_transfer()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        var pr = Guid.NewGuid();
        var rs = await Task.WhenAll(Post(c, pr, "race"), Post(c, pr, "race"));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Created }, rs.Select(r => r.StatusCode).Order().ToArray());
        var ids = (await Task.WhenAll(rs.Select(Json))).Select(j => j.GetProperty("id").GetGuid()).Distinct();
        Assert.Single(ids);
        var rows = await Json(await c.GetAsync($"/transfers?payment_ref={pr}"));
        Assert.Equal(1, rows.GetArrayLength());
    }

    [Fact]
    public async Task FailPayee_is_500_and_stores_nothing()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { failPayee = true });
        var pr = Guid.NewGuid();
        var r = await Post(c, pr, "k");
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Equal("bank refused", (await Json(r)).GetProperty("error").GetString());
        var rows = await Json(await c.GetAsync($"/transfers?payment_ref={pr}"));
        Assert.Equal(0, rows.GetArrayLength());
    }

    [Fact]
    public async Task FailPayee_with_a_name_refuses_only_that_payee()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { failPayee = "Broken Ltd" });
        var broken = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(new { paymentRef = Guid.NewGuid(), amount = 5m, currency = "GBP", payee = "Broken Ltd" }),
        };
        Assert.Equal(HttpStatusCode.InternalServerError, (await c.SendAsync(broken)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Post(c, Guid.NewGuid(), "other")).StatusCode);
    }

    [Fact]
    public async Task Slow_stores_before_it_answers()
    {
        await using var app = await Start();
        var c = app.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { slow = 1 });
        var pr = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var post = Post(c, pr);
        await Task.Delay(300);
        var during = await Json(await c.GetAsync($"/transfers?payment_ref={pr}"));
        Assert.False(post.IsCompleted);
        Assert.Equal(1, during.GetArrayLength());
        var r = await post;
        Assert.True(sw.ElapsedMilliseconds >= SlowMs);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        // The counter is spent: the next call is quick.
        sw.Restart();
        await Post(c, pr);
        Assert.True(sw.ElapsedMilliseconds < SlowMs);
    }
}
