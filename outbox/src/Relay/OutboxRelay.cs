using System.Diagnostics;
using System.Text.Json.Nodes;
using Amazon.SQS;
using Amazon.SQS.Model;
using Lab.Common;
using Npgsql;

namespace Lab.Relay;

/// The polling relay: lock unsent outbox rows, publish each to SQS, mark it, commit. One poll is `PublishBatch`.
public sealed class OutboxRelay : IDisposable
{
    public const string SourceName = "Lab.Relay";
    static readonly ActivitySource Source = new(SourceName);

    readonly NpgsqlDataSource _db;
    readonly Faults _faults;
    readonly ILogger<OutboxRelay> _log;
    readonly string _sqsUrl;
    readonly string _queueName;
    readonly int _batchSize;
    readonly IAmazonSQS _sqs;
    string? _queueUrl;
    DateTime? _queueDownUntil;
    int? _queueDownSecs;

    public OutboxRelay(NpgsqlDataSource db, Faults faults, IConfiguration config, ILogger<OutboxRelay> log)
    {
        _db = db;
        _faults = faults;
        _log = log;
        _sqsUrl = config["Sqs:Url"] ?? Sqs.DefaultUrl;
        _queueName = config["Sqs:Queue"] ?? "payments";
        _batchSize = config.GetValue("Relay:BatchSize", 10);
        _sqs = Sqs.Client(_sqsUrl);
    }

    sealed record Row(long Id, Guid PaymentId, string Body, string? Traceparent);

    /// One poll. Returns how many rows were sent and marked. A failed send rolls the whole batch back: rows sent earlier in
    /// the batch go out again next poll, a duplicate the sender's inbox absorbs. `dieAfterSend` throws out of the batch.
    public async Task<int> PublishBatch(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var rows = new List<Row>();
        await using (var select = new NpgsqlCommand($"""
            SELECT id, payment_id, body::text, traceparent FROM api.outbox
            WHERE published_at IS NULL ORDER BY id LIMIT {_batchSize} FOR UPDATE SKIP LOCKED
            """, conn, tx))
        await using (var r = await select.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                rows.Add(new Row(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));

        var sent = 0;
        foreach (var row in rows)
        {
            using var activity = Source.StartActivity("publish payment", ActivityKind.Producer, Propagation.Parent(row.Traceparent));
            try
            {
                await Send(row, activity?.Id ?? row.Traceparent, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogError("Could not publish {PaymentId}: {Why}", row.PaymentId, e.Message);
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
                await tx.RollbackAsync(CancellationToken.None);
                return 0;
            }

            if (_faults.TakeOne("dieAfterSend"))
            {
                _log.LogWarning("Relay died after sending {PaymentId}, before marking it", row.PaymentId);
                activity?.SetStatus(ActivityStatusCode.Error, "relay died after sending, before marking the row (dieAfterSend)");
                await tx.RollbackAsync(CancellationToken.None);
                throw new InvalidOperationException($"relay died after sending {row.PaymentId}, before marking it (dieAfterSend)");
            }

            await using (var mark = new NpgsqlCommand("UPDATE api.outbox SET published_at = now() WHERE id = $1", conn, tx))
            {
                mark.Parameters.AddWithValue(row.Id);
                await mark.ExecuteNonQueryAsync(ct);
            }
            await using (var status = new NpgsqlCommand("UPDATE api.payments SET status = 'sent' WHERE id = $1", conn, tx))
            {
                status.Parameters.AddWithValue(row.PaymentId);
                await status.ExecuteNonQueryAsync(ct);
            }
            _log.LogInformation("Published payment {PaymentId} (outbox row {OutboxId})", row.PaymentId, row.Id);
            sent++;
        }

        await tx.CommitAsync(ct);
        return sent;
    }

    async Task Send(Row row, string? traceparent, CancellationToken ct)
    {
        var request = new SendMessageRequest
        {
            MessageBody = row.Body,
            MessageAttributes = new()
            {
                ["payment-id"] = new MessageAttributeValue { DataType = "String", StringValue = row.PaymentId.ToString() },
            },
        };
        if (traceparent is not null)
            request.MessageAttributes["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = traceparent };

        if (QueueDown())
        {
            // queueDown: the same calls, to an address where nothing listens (connection refused), no retries.
            using var dead = Sqs.Client(Sqs.DeadUrl, maxErrorRetry: 0);
            request.QueueUrl = (await dead.GetQueueUrlAsync(_queueName, ct)).QueueUrl;
            await dead.SendMessageAsync(request, ct);
            return;
        }
        _queueUrl ??= (await _sqs.GetQueueUrlAsync(_queueName, ct)).QueueUrl;
        request.QueueUrl = _queueUrl;
        await _sqs.SendMessageAsync(request, ct);
    }

    /// The fault's value is seconds: the first poll that sees it starts the clock, a changed value restarts it, and
    /// clearing the fault (or setting 0) ends the outage at once. When the clock runs out the fault is set back to 0.
    bool QueueDown()
    {
        if (_faults.Number("queueDown") is not (> 0 and var secs))
        {
            _queueDownUntil = null;
            _queueDownSecs = null;
            return false;
        }
        if (_queueDownUntil is null || _queueDownSecs != secs)
        {
            _queueDownSecs = secs;
            _queueDownUntil = DateTime.UtcNow.AddSeconds(secs);
            return true;
        }
        if (DateTime.UtcNow < _queueDownUntil) return true;
        _queueDownUntil = null;
        _queueDownSecs = null;
        _faults.Set(new JsonObject { ["queueDown"] = 0 });
        return false;
    }

    public void Dispose() => _sqs.Dispose();
}

/// Runs a poll every `Relay:PollMs` (default 500 ms).
public sealed class RelayWorker(OutboxRelay relay, IConfiguration config, ILogger<RelayWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var pollMs = config.GetValue("Relay:PollMs", 500);
        while (!stop.IsCancellationRequested)
        {
            try { await relay.PublishBatch(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError("Poll failed: {Why}", e.Message); }
            try { await Task.Delay(pollMs, stop); } catch (OperationCanceledException) { break; }
        }
    }
}
