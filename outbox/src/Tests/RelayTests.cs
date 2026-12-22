using System.Diagnostics;
using System.Text.Json.Nodes;
using Amazon.SQS.Model;
using Lab.Api;
using Lab.Common;
using Lab.Relay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lab.Tests;

public class RelayTests
{
    sealed class ListLogger : ILogger<OutboxRelay>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => true;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f)
        {
            lock (Lines) Lines.Add(f(s, x));
        }
    }

    sealed record Rig(string Db, string Queue, Faults Faults, ListLogger Log, NpgsqlDataSource Source)
    {
        public OutboxRelay NewRelay() => new(Source, Faults, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sqs:Url"] = TestQueues.Url,
            ["Sqs:Queue"] = Queue[(Queue.LastIndexOf('/') + 1)..],
        }).Build(), Log);
    }

    static async Task<Rig> Start()
    {
        var db = await TestDb.NewDatabase();
        var source = NpgsqlDataSource.Create(db);
        await new ApiDb(source).CreateTables(); // the api owns the tables; the relay creates none
        return new Rig(db, (await TestQueues.New("relay")).Main, new Faults(), new ListLogger(), source);
    }

    static async Task<Guid> Seed(Rig rig, string? traceparent = null)
    {
        var id = Guid.NewGuid();
        await using var conn = await rig.Source.OpenConnectionAsync();
        await using var batch = new NpgsqlBatch(conn)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("INSERT INTO api.payments (id, amount, currency, payee, status) VALUES ($1, 10, 'GBP', 'acme', 'accepted')")
                    { Parameters = { new() { Value = id } } },
                new NpgsqlBatchCommand("INSERT INTO api.outbox (payment_id, type, body, traceparent) VALUES ($1, 'payment.accepted', jsonb_build_object('id', $1::text, 'payee', 'acme'), $2)")
                    { Parameters = { new() { Value = id }, new() { Value = (object?)traceparent ?? DBNull.Value } } },
            },
        };
        await batch.ExecuteNonQueryAsync();
        return id;
    }

    static ActivityListener Listen(List<Activity> seen)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == OutboxRelay.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => { lock (seen) seen.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    static async Task<List<Message>> Drain(string queue)
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var all = new List<Message>();
        while (true)
        {
            var got = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = queue, MaxNumberOfMessages = 10, WaitTimeSeconds = 1, MessageAttributeNames = ["All"],
            });
            if (got.Messages is not { Count: > 0 }) return all;
            all.AddRange(got.Messages);
        }
    }

    static async Task<long> Count(string db, string sql)
    {
        await using var conn = new NpgsqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Publishes_and_marks_a_row()
    {
        var rig = await Start();
        var id = await Seed(rig);
        using var listener = Listen(new List<Activity>()); // as in the service, where OpenTelemetry listens
        using var relay = rig.NewRelay();
        Assert.Equal(1, await relay.PublishBatch(default));

        var msgs = await Drain(rig.Queue);
        var m = Assert.Single(msgs);
        Assert.Equal(id.ToString(), m.MessageAttributes["payment-id"].StringValue);
        Assert.True(m.MessageAttributes.ContainsKey("traceparent"));
        Assert.Contains(id.ToString(), m.Body);
        Assert.Equal(1, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NOT NULL"));
        Assert.Equal(1, await Count(rig.Db, $"SELECT count(*) FROM api.payments WHERE id = '{id}' AND status = 'sent'"));
        Assert.Equal(0, await relay.PublishBatch(default));
    }

    [Fact]
    public async Task Publish_span_is_in_the_rows_trace()
    {
        var rig = await Start();
        const string trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        await Seed(rig, $"00-{trace}-00f067aa0ba902b7-01");
        var seen = new List<Activity>();
        using var listener = Listen(seen);
        using var relay = rig.NewRelay();
        await relay.PublishBatch(default);

        var a = Assert.Single(seen);
        Assert.Equal("publish payment", a.OperationName);
        Assert.Equal(ActivityKind.Producer, a.Kind);
        Assert.Equal(trace, a.TraceId.ToString());
        var m = Assert.Single(await Drain(rig.Queue));
        Assert.Equal(a.Id, m.MessageAttributes["traceparent"].StringValue);
    }

    [Fact]
    public async Task QueueDown_leaves_the_row_and_logs_why()
    {
        var rig = await Start();
        var id = await Seed(rig);
        using var relay = rig.NewRelay();
        rig.Faults.Set(new JsonObject { ["queueDown"] = 1 });
        Assert.Equal(0, await relay.PublishBatch(default));

        var why = Assert.Single(rig.Log.Lines, l => l.StartsWith($"Could not publish {id}: "));
        // The SDK says "(elasticmq:1)" with the OS reason: refused in the lab, "Resource temporarily unavailable" here
        // where the test network has no host elasticmq. Either way the dead address is the named cause.
        Assert.Contains("elasticmq:1", why);
        Assert.Equal(1, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NULL"));
        Assert.Equal(1, await Count(rig.Db, $"SELECT count(*) FROM api.payments WHERE id = '{id}' AND status = 'accepted'"));

        await Task.Delay(1200); // the fault's second is up
        Assert.Equal(1, await relay.PublishBatch(default));
        Assert.Single(await Drain(rig.Queue));
        Assert.Equal(0, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NULL"));
    }

    [Fact]
    public async Task Clearing_queueDown_ends_the_outage_and_a_failed_publish_span_is_an_error()
    {
        var rig = await Start();
        await Seed(rig);
        var seen = new List<Activity>();
        using var listener = Listen(seen);
        using var relay = rig.NewRelay();
        rig.Faults.Set(new JsonObject { ["queueDown"] = 30 });
        Assert.Equal(0, await relay.PublishBatch(default));
        Assert.Equal(ActivityStatusCode.Error, Assert.Single(seen).Status);

        rig.Faults.Clear();
        Assert.Equal(1, await relay.PublishBatch(default));
        Assert.Single(await Drain(rig.Queue));
    }

    [Fact]
    public async Task DieAfterSend_sends_twice()
    {
        var rig = await Start();
        var id = await Seed(rig);
        using var relay = rig.NewRelay();
        var seen = new List<Activity>();
        using var listener = Listen(seen);
        rig.Faults.Set(new JsonObject { ["dieAfterSend"] = 1 });
        await Assert.ThrowsAnyAsync<Exception>(() => relay.PublishBatch(default));
        Assert.Equal(ActivityStatusCode.Error, Assert.Single(seen).Status);
        Assert.Contains(rig.Log.Lines, l => l == $"Relay died after sending {id}, before marking it");
        Assert.Equal(1, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NULL"));

        Assert.Equal(1, await relay.PublishBatch(default));
        var msgs = await Drain(rig.Queue);
        Assert.Equal(2, msgs.Count);
        Assert.All(msgs, m => Assert.Equal(id.ToString(), m.MessageAttributes["payment-id"].StringValue));
        Assert.Equal(1, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NOT NULL"));
    }

    [Fact]
    public async Task Two_relays_send_each_row_once()
    {
        var rig = await Start();
        for (var i = 0; i < 20; i++) await Seed(rig);
        async Task Loop()
        {
            using var relay = rig.NewRelay();
            while (await relay.PublishBatch(default) > 0) { }
        }
        await Task.WhenAll(Loop(), Loop());

        var msgs = await Drain(rig.Queue);
        Assert.Equal(20, msgs.Count);
        Assert.Equal(20, msgs.Select(m => m.MessageAttributes["payment-id"].StringValue).Distinct().Count());
        Assert.Equal(0, await Count(rig.Db, "SELECT count(*) FROM api.outbox WHERE published_at IS NULL"));
    }
}
