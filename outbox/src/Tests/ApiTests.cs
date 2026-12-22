using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;
using Amazon.SQS.Model;
using Lab.Api;
using Lab.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Lab.Tests;

public class ApiTests
{
    sealed class Harness(WebApplicationFactory<Entry> app, string db, string? queue) : IAsyncDisposable
    {
        public WebApplicationFactory<Entry> App { get; } = app;
        public string Db { get; } = db;
        public string? Queue { get; } = queue;
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    static async Task<Harness> Start(bool withQueue = false, int? lease = null)
    {
        var db = await TestDb.NewDatabase();
        string? queue = null;
        if (withQueue) queue = (await TestQueues.New("api")).Main;
        var app = new WebApplicationFactory<Entry>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Db", db);
            b.UseSetting("Api:AnswerLostMs", "2500");
            b.UseSetting("Api:HoldBeforeCommitMs", lease is null ? "1500" : "2500");
            if (lease is not null) b.UseSetting("Api:LeaseSeconds", lease.ToString());
            if (queue is not null)
            {
                b.UseSetting("Sqs:Url", TestQueues.Url);
                b.UseSetting("Sqs:Queue", queue[(queue.LastIndexOf('/') + 1)..]);
            }
        });
        return new Harness(app, db, queue);
    }

    static object Good(string payee = "acme", decimal amount = 12.5m) => new { amount, currency = "GBP", payee };

    static Task<HttpResponseMessage> Post(HttpClient c, object body, string? key = "k1", string? traceparent = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/payments") { Content = JsonContent.Create(body) };
        if (key is not null) req.Headers.Add("Idempotency-Key", key);
        if (traceparent is not null) req.Headers.Add("traceparent", traceparent);
        return c.SendAsync(req);
    }

    static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    static async Task<long> Count(string db, string sql)
    {
        await using var conn = new NpgsqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task First_request_is_201_with_one_payment_and_one_outbox_row()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        var r = await Post(c, Good());
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.False(r.Headers.Contains("Idempotent-Replayed"));
        var j = await Json(r);
        var id = j.GetProperty("id").GetGuid();
        Assert.Equal("accepted", j.GetProperty("status").GetString());
        Assert.Equal(12.5m, j.GetProperty("amount").GetDecimal());
        Assert.Equal("GBP", j.GetProperty("currency").GetString());
        Assert.Equal("acme", j.GetProperty("payee").GetString());
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.payments"));
        var outbox = await Json(await c.GetAsync($"/lab/outbox?payment={id}"));
        Assert.Equal(1, outbox.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, outbox[0].GetProperty("published_at").ValueKind);
        Assert.Equal(1, await Count(h.Db, $"SELECT count(*) FROM api.outbox WHERE payment_id = '{id}' AND type = 'payment.accepted' AND body->>'id' = '{id}'"));
        var got = await c.GetAsync($"/payments/{id}");
        Assert.Equal("accepted", (await Json(got)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/payments/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Outbox_row_carries_the_traceparent()
    {
        await using var h = await Start();
        const string trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        var r = await Post(h.App.CreateClient(), Good(), "kt", $"00-{trace}-00f067aa0ba902b7-01");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        await using var conn = new NpgsqlConnection(h.Db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT traceparent FROM api.outbox", conn);
        var tp = (string?)await cmd.ExecuteScalarAsync();
        Assert.NotNull(tp);
        Assert.Equal(trace, tp!.Split('-')[1]);
    }

    [Fact]
    public async Task Same_key_same_body_replays()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        var first = await Post(c, Good());
        var second = await Post(c, Good());
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal((await Json(first)).GetProperty("id").GetGuid(), (await Json(second)).GetProperty("id").GetGuid());
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.payments"));
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.outbox"));
    }

    [Fact]
    public async Task Same_key_other_body_is_422()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        await Post(c, Good());
        var r = await Post(c, Good(amount: 99m));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("this key was used for a different request", (await Json(r)).GetProperty("error").GetString());
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.payments"));
    }

    static async Task Exec(string db, string sql)
    {
        await using var conn = new NpgsqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    // The hash of Good() as the API computes it; found by posting once on a scratch database.
    static async Task<string> HashOf(object body)
    {
        await using var h = await Start();
        await Post(h.App.CreateClient(), body, "scratch");
        await using var conn = new NpgsqlConnection(h.Db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT request_hash FROM api.idempotency", conn);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task In_progress_key_is_409()
    {
        var hash = await HashOf(Good());
        await using var h = await Start();
        var c = h.App.CreateClient(); // starting the app creates the tables
        await Exec(h.Db, $"INSERT INTO api.idempotency (key, request_hash, status) VALUES ('busy', '{hash}', 'in_progress')");
        var r = await Post(c, Good(), "busy");
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("a request with this key is in progress", (await Json(r)).GetProperty("error").GetString());
        // A different body on that key is still 422, not 409.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(c, Good(amount: 1m), "busy")).StatusCode);
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.payments"));
    }

    [Fact]
    public async Task In_progress_key_older_than_the_lease_is_taken_over()
    {
        var hash = await HashOf(Good());
        await using var h = await Start();
        var c = h.App.CreateClient(); // starting the app creates the tables
        await Exec(h.Db, $"INSERT INTO api.idempotency (key, request_hash, status, created_at) VALUES ('stale', '{hash}', 'in_progress', now() - interval '31 seconds')");
        // A different body is still refused.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(c, Good(amount: 1m), "stale")).StatusCode);
        var r = await Post(c, Good(), "stale");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.payments"));
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.idempotency WHERE status = 'done'"));
    }

    [Fact]
    public async Task Missing_key_is_400()
    {
        await using var h = await Start();
        var r = await Post(h.App.CreateClient(), Good(), key: null);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.payments"));
    }

    [Theory]
    [InlineData("""{"amount":10,"currency":"GBP"}""")]
    [InlineData("""{"amount":0,"currency":"GBP","payee":"acme"}""")]
    [InlineData("""{"amount":-5,"currency":"GBP","payee":"acme"}""")]
    [InlineData("""{"amount":10,"currency":"GB","payee":"acme"}""")]
    [InlineData("""{"amount":10,"currency":"GBPP","payee":"acme"}""")]
    [InlineData("not json")]
    public async Task Bad_body_is_400_and_the_key_is_not_stored(string bad)
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/payments")
        { Content = new StringContent(bad, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("Idempotency-Key", "fix-me");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(req)).StatusCode);
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.idempotency"));
        Assert.Equal(HttpStatusCode.Created, (await Post(c, Good(), "fix-me")).StatusCode);
    }

    [Fact]
    public async Task AnswerLost_commits_before_the_wait()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { answerLost = true });
        var slow = h.App.CreateClient();
        slow.Timeout = TimeSpan.FromSeconds(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Post(slow, Good("lost")));
        var rows = await Json(await c.GetAsync("/lab/payments?payee=lost"));
        Assert.Equal(1, rows.GetArrayLength());
        // The retry with the same key is a replay and is quick.
        var retry = await Post(c, Good("lost"));
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(rows[0].GetProperty("id").GetGuid(), (await Json(retry)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task HoldBeforeCommit_shows_in_progress_meanwhile()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { holdBeforeCommit = true });
        var first = Post(c, Good("held"), "race");
        JsonElement? seen = null;
        for (var i = 0; i < 20 && seen is null; i++)
        {
            await Task.Delay(100);
            var s = await c.GetAsync("/lab/idempotency/race");
            if (s.IsSuccessStatusCode) seen = await Json(s);
        }
        Assert.Equal("in_progress", seen!.Value.GetProperty("status").GetString());
        Assert.False(first.IsCompleted);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(c, Good("held"), "race")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await first).StatusCode);
        Assert.Equal(1, (await Json(await c.GetAsync("/lab/payments?payee=held"))).GetArrayLength());
        Assert.Equal("done", (await Json(await c.GetAsync("/lab/idempotency/race"))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task DualWrite_with_publishFails_is_500_and_the_payment_exists()
    {
        await using var h = await Start(withQueue: true);
        var c = h.App.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { publishFails = true });
        var r = await c.PostAsJsonAsync("/payments/dual-write", Good("dual"));
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var j = await Json(r);
        Assert.StartsWith("saved the payment, could not publish it: ", j.GetProperty("error").GetString());
        Assert.False(j.TryGetProperty("id", out _));
        Assert.Equal(1, (await Json(await c.GetAsync("/lab/payments?payee=dual"))).GetArrayLength());
        var sqs = Sqs.Client(TestQueues.Url);
        var msgs = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = h.Queue, WaitTimeSeconds = 0 });
        Assert.Empty(msgs.Messages ?? []);
    }

    [Fact]
    public async Task DualWrite_publishes_to_the_queue()
    {
        await using var h = await Start(withQueue: true);
        var c = h.App.CreateClient();
        var r = await c.PostAsJsonAsync("/payments/dual-write", Good("dual2"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var id = (await Json(r)).GetProperty("id").GetGuid();
        var sqs = Sqs.Client(TestQueues.Url);
        var msgs = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = h.Queue, WaitTimeSeconds = 2 });
        var m = Assert.Single(msgs.Messages!);
        Assert.Equal(id, JsonDocument.Parse(m.Body).RootElement.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Reset_empties_the_tables_and_clears_faults()
    {
        await using var h = await Start();
        var c = h.App.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { answerLost = true });
        await c.PostAsync("/lab/reset", null);
        var r = await Post(c, Good());
        Assert.Equal(HttpStatusCode.Created, r.StatusCode); // would take 2.5 s with the fault; the test only needs it to work
        await c.PostAsync("/lab/reset", null);
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.payments"));
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.idempotency"));
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.outbox"));
    }

    [Fact]
    public async Task Slow_first_owner_cannot_commit_after_a_takeover()
    {
        await using var h = await Start(lease: 1);
        var c = h.App.CreateClient();
        await c.PostAsJsonAsync("/lab/faults", new { holdBeforeCommit = true });
        var a = Post(c, Good("slow"), "stall"); // claims, then holds 2.5 s
        await Task.Delay(1300);                  // past the 1 s lease
        var b = Post(c, Good("slow"), "stall");  // takes the key over, holds 2.5 s too
        var (ra, rb) = (await a, await b);
        Assert.Equal(HttpStatusCode.Conflict, ra.StatusCode); // A's claim is gone: it commits nothing
        Assert.Equal(HttpStatusCode.Created, rb.StatusCode);
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.payments"));
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.outbox"));
        Assert.Equal("done", (await Json(await c.GetAsync("/lab/idempotency/stall"))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Release_only_deletes_its_own_claim()
    {
        await using var h = await Start(lease: 1);
        h.App.CreateClient(); // starting the app creates the tables
        var keys = h.App.Services.GetRequiredService<IdempotencyStore>();
        var a = Assert.IsType<Claim.New>(await keys.Claim("k", "h"));
        await Task.Delay(1200);
        var b = Assert.IsType<Claim.New>(await keys.Claim("k", "h"));
        Assert.NotEqual(a.Token, b.Token);
        await keys.Release("k", a.Token); // A's late failure
        Assert.Equal(1, await Count(h.Db, "SELECT count(*) FROM api.idempotency WHERE key = 'k'"));
        await keys.Release("k", b.Token);
        Assert.Equal(0, await Count(h.Db, "SELECT count(*) FROM api.idempotency WHERE key = 'k'"));
    }
}
