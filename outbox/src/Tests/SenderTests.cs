using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.SQS.Model;
using Lab.Common;
using Lab.Sender;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Lab.Tests;

public class SenderTests
{
    sealed record Rig(
        WebApplicationFactory<Lab.Bank.Entry> BankApp, HttpClient BankClient, Faults BankFaults, Faults Faults,
        string Db, string Queue, string Dlq, Inbox Inbox, BankAdapter Adapter) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Adapter.Dispose();
            BankClient.Dispose();
            await BankApp.DisposeAsync();
        }

        public async Task<List<JsonElement>> Transfers(Guid pr)
        {
            var r = await BankClient.GetAsync($"/transfers?payment_ref={pr}");
            return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
        }
    }

    // Bank slow fault: 1500 ms; the adapter's bank timeout: 400 ms. The queue's visibility timeout is `visibility` seconds.
    static async Task<Rig> Start(int visibility = 2)
    {
        var bankApp = new WebApplicationFactory<Lab.Bank.Entry>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Db", TestDb.NewDatabase().GetAwaiter().GetResult());
            b.UseSetting("Bank:SlowMs", "1500");
        });
        var db = await TestDb.NewDatabase();
        var inbox = new Inbox(NpgsqlDataSource.Create(db));
        await inbox.CreateTables();
        var (queue, dlq) = await TestQueues.New("sender", visibility);
        var faults = new Faults();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sqs:Url"] = TestQueues.Url,
            ["Sqs:Queue"] = queue[(queue.LastIndexOf('/') + 1)..],
            ["Sender:BankTimeoutMs"] = "400",
            ["Sender:WaitSeconds"] = "1",
        }).Build();
        var client = bankApp.CreateClient();
        var adapter = new BankAdapter(inbox, bankApp.CreateClient(), faults, config, NullLogger<BankAdapter>.Instance);
        return new Rig(bankApp, client, bankApp.Services.GetRequiredService<Faults>(), faults, db, queue, dlq, inbox, adapter);
    }

    static async Task Send(Rig rig, Guid id, string? body = null, string? traceparent = null, bool attribute = true)
    {
        var req = new SendMessageRequest
        {
            QueueUrl = rig.Queue,
            MessageBody = body ?? JsonSerializer.Serialize(new { id, status = "accepted", amount = 10.5m, currency = "GBP", payee = "acme" }),
            MessageAttributes = new(),
        };
        if (attribute) req.MessageAttributes["payment-id"] = new MessageAttributeValue { DataType = "String", StringValue = id.ToString() };
        if (traceparent is not null) req.MessageAttributes["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = traceparent };
        await Sqs.Client(TestQueues.Url).SendMessageAsync(req);
    }

    /// Keeps handling until a message is handled (the queue may be hiding it for a visibility timeout).
    static async Task<string> Next(Rig rig)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
            if (await rig.Adapter.HandleOne(default) is { } outcome) return outcome;
        throw new TimeoutException("no message came back within 15 s");
    }

    static async Task<List<(int Count, string Outcome)>> Deliveries(Rig rig, Guid id)
    {
        await using var conn = new NpgsqlConnection(rig.Db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT receive_count, outcome FROM sender.deliveries WHERE payment_id = $1 ORDER BY id", conn);
        cmd.Parameters.AddWithValue(id);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<(int, string)>();
        while (await r.ReadAsync()) rows.Add((r.GetInt32(0), r.GetString(1)));
        return rows;
    }

    static async Task<int> Depth(string queue)
    {
        var a = (await Sqs.Client(TestQueues.Url).GetQueueAttributesAsync(queue,
            ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"])).Attributes!;
        return int.Parse(a["ApproximateNumberOfMessages"]) + int.Parse(a["ApproximateNumberOfMessagesNotVisible"]);
    }

    [Fact]
    public async Task Pays_once_and_deletes()
    {
        await using var rig = await Start();
        var id = Guid.NewGuid();
        await Send(rig, id);
        Assert.Equal("paid", await rig.Adapter.HandleOne(default));
        Assert.Single(await rig.Transfers(id));
        Assert.True(await rig.Inbox.Has(id));
        Assert.Equal(0, await Depth(rig.Queue));
        Assert.Equal([(1, "paid")], await Deliveries(rig, id));
        Assert.Null(await rig.Adapter.HandleOne(default));
    }

    [Fact]
    public async Task Second_copy_is_a_duplicate()
    {
        await using var rig = await Start();
        var id = Guid.NewGuid();
        await Send(rig, id);
        await Send(rig, id);
        Assert.Equal("paid", await rig.Adapter.HandleOne(default));
        Assert.Equal("duplicate", await rig.Adapter.HandleOne(default));
        Assert.Single(await rig.Transfers(id));
        Assert.Equal(0, await Depth(rig.Queue));
        Assert.Equal(["paid", "duplicate"], (await Deliveries(rig, id)).Select(d => d.Outcome));
    }

    [Fact]
    public async Task Bank_timeout_leaves_the_message_and_the_retry_replays()
    {
        await using var rig = await Start();
        var id = Guid.NewGuid();
        await Send(rig, id);
        rig.BankFaults.Set(new JsonObject { ["slow"] = 1 });
        Assert.Equal("bank-timeout", await rig.Adapter.HandleOne(default));
        Assert.False(await rig.Inbox.Has(id));
        Assert.Equal("replayed", await Next(rig)); // after the visibility timeout
        Assert.True(await rig.Inbox.Has(id));
        Assert.Single(await rig.Transfers(id));
        Assert.Equal([(1, "bank-timeout"), (2, "replayed")], await Deliveries(rig, id));
    }

    [Fact]
    public async Task NoIdempotencyKey_and_a_timeout_pay_twice()
    {
        await using var rig = await Start();
        var id = Guid.NewGuid();
        await Send(rig, id);
        rig.Faults.Set(new JsonObject { ["noIdempotencyKey"] = true });
        rig.BankFaults.Set(new JsonObject { ["slow"] = 1 });
        Assert.Equal("bank-timeout", await rig.Adapter.HandleOne(default));
        Assert.Equal("paid", await Next(rig));
        Assert.Equal(2, (await rig.Transfers(id)).Count);
    }

    [Fact]
    public async Task Bank_error_three_times_goes_to_the_dlq()
    {
        await using var rig = await Start(visibility: 1);
        var id = Guid.NewGuid();
        await Send(rig, id);
        rig.BankFaults.Set(new JsonObject { ["failPayee"] = true });
        for (var i = 0; i < 3; i++) Assert.Equal("bank-error", await Next(rig));
        Assert.Equal([(1, "bank-error"), (2, "bank-error"), (3, "bank-error")], await Deliveries(rig, id));

        // ElasticMQ moves it on the receive attempt after the third, so keep receiving.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await Depth(rig.Dlq) == 0 && DateTime.UtcNow < deadline) await rig.Adapter.HandleOne(default);
        Assert.Equal(1, await Depth(rig.Dlq));
        Assert.Equal(0, await Depth(rig.Queue));
        Assert.Empty(await rig.Transfers(id));
    }

    [Fact]
    public async Task Unreadable_message_is_recorded_and_left()
    {
        await using var rig = await Start(visibility: 1);
        var id = Guid.NewGuid();
        await Send(rig, id, body: "this is not json");
        Assert.Equal("unreadable", await rig.Adapter.HandleOne(default));
        Assert.Equal(1, await Depth(rig.Queue));
        Assert.Equal([(1, "unreadable")], await Deliveries(rig, id)); // payment id from the attribute

        // A body with no payment id, and no attribute either: still recorded (payment_id null), still left.
        await Send(rig, Guid.NewGuid(), body: """{"amount": 5}""", attribute: false);
        Assert.Equal("unreadable", await Next(rig));

        // The sender keeps running: a good message is paid; the bad ones reach the DLQ after 3 receives.
        var good = Guid.NewGuid();
        await Send(rig, good);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await Depth(rig.Dlq) < 2 && DateTime.UtcNow < deadline) await rig.Adapter.HandleOne(default);
        Assert.Equal(2, await Depth(rig.Dlq));
        Assert.True(await rig.Inbox.Has(good));
    }

    [Fact]
    public async Task Process_span_is_in_the_messages_trace()
    {
        await using var rig = await Start();
        const string trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        var parent = $"00-{trace}-00f067aa0ba902b7-01";
        var seen = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == BankAdapter.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => { lock (seen) seen.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);

        await Send(rig, Guid.NewGuid(), traceparent: parent);
        Assert.Equal("paid", await rig.Adapter.HandleOne(default));
        Assert.Null(await rig.Adapter.HandleOne(default)); // an empty poll makes no span

        var a = Assert.Single(seen);
        Assert.Equal("process payment", a.OperationName);
        Assert.Equal(ActivityKind.Consumer, a.Kind);
        Assert.Equal(trace, a.TraceId.ToString());
        Assert.Equal("00f067aa0ba902b7", a.ParentSpanId.ToString());
    }
}
