using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Lab.Common;
using OpenTelemetry;

namespace Lab.Sender;

/// The bank adapter: one message at a time from `payments`, one call to the bank for it. The inbox drops a message for a
/// payment already paid; the `Idempotency-Key` header makes the bank drop a repeated call. Failures leave the message on
/// the queue: SQS shows it again after the visibility timeout, and after 3 receives moves it to the dead-letter queue.
public sealed class BankAdapter : IDisposable
{
    public const string SourceName = "Lab.Sender";
    static readonly ActivitySource Source = new(SourceName);

    /// Config key `Sender:WaitSeconds` (long-poll wait of one receive).
    public const int DefaultWaitSeconds = 1;
    /// Config key `Sender:BankTimeoutMs`.
    public const int DefaultBankTimeoutMs = 2000;

    readonly Inbox _inbox;
    readonly HttpClient _bank;
    readonly Faults _faults;
    readonly ILogger<BankAdapter> _log;
    readonly string _queueName;
    readonly int _waitSeconds;
    readonly TimeSpan _bankTimeout;
    readonly IAmazonSQS _sqs;
    string? _queueUrl;

    public BankAdapter(Inbox inbox, HttpClient bank, Faults faults, IConfiguration config, ILogger<BankAdapter> log)
    {
        _inbox = inbox;
        _bank = bank;
        _faults = faults;
        _log = log;
        _queueName = config["Sqs:Queue"] ?? "payments";
        _waitSeconds = config.GetValue("Sender:WaitSeconds", DefaultWaitSeconds);
        _bankTimeout = TimeSpan.FromMilliseconds(config.GetValue("Sender:BankTimeoutMs", DefaultBankTimeoutMs));
        _sqs = Sqs.Client(config["Sqs:Url"] ?? Sqs.DefaultUrl);
    }

    sealed record Payment(Guid Id, decimal Amount, string Currency, string Payee);

    /// Receives one message and handles it. Returns the outcome (`paid`, `replayed`, `duplicate`, `bank-timeout`,
    /// `bank-error`, `unreadable`), or null when the queue had nothing.
    public async Task<string?> HandleOne(CancellationToken ct)
    {
        _queueUrl ??= (await _sqs.GetQueueUrlAsync(_queueName, ct)).QueueUrl;

        ReceiveMessageResponse got;
        using (SuppressInstrumentationScope.Begin()) // an empty poll is not worth a trace
        {
            got = await _sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = _queueUrl,
                MaxNumberOfMessages = 1,
                WaitTimeSeconds = _waitSeconds,
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = ["ApproximateReceiveCount"],
            }, ct);
        }
        if (got.Messages is not { Count: > 0 }) return null;
        var message = got.Messages[0];

        var receiveCount = message.Attributes is { } a && a.TryGetValue("ApproximateReceiveCount", out var rc) && int.TryParse(rc, out var n) ? n : 0;
        var attributes = message.MessageAttributes ?? []; // null when the message has none
        attributes.TryGetValue("traceparent", out var tp);
        attributes.TryGetValue("payment-id", out var pid);
        var attributePaymentId = Guid.TryParse(pid?.StringValue, out var g) ? g : (Guid?)null;

        using var activity = Source.StartActivity("process payment", ActivityKind.Consumer, Propagation.Parent(tp?.StringValue));
        var payment = Read(message.Body);
        var paymentId = payment?.Id ?? attributePaymentId;

        string outcome;
        if (payment is null)
            outcome = "unreadable";
        else if (await _inbox.Has(payment.Id))
        {
            outcome = "duplicate";
            await _sqs.DeleteMessageAsync(_queueUrl, message.ReceiptHandle, ct);
        }
        else
        {
            var (result, transferId) = await CallBank(payment, ct);
            outcome = result;
            if (outcome is "paid" or "replayed")
            {
                await _inbox.Add(payment.Id, transferId);
                await _sqs.DeleteMessageAsync(_queueUrl, message.ReceiptHandle, ct);
            }
        }

        if (outcome is not ("paid" or "replayed" or "duplicate"))
            activity?.SetStatus(ActivityStatusCode.Error, outcome);
        await _inbox.Record(paymentId, message.MessageId, receiveCount, outcome);
        _log.LogInformation("Delivery {ReceiveCount} of {PaymentId}: {Outcome}", receiveCount, paymentId, outcome);
        return outcome;
    }

    static Payment? Read(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!Guid.TryParse(r.GetProperty("id").GetString(), out var id)) return null;
            return new Payment(id, r.GetProperty("amount").GetDecimal(), r.GetProperty("currency").GetString()!, r.GetProperty("payee").GetString()!);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    async Task<(string Outcome, Guid? TransferId)> CallBank(Payment p, CancellationToken ct)
    {
        Guid? transferId = null;
        var req = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(new { paymentRef = p.Id, amount = p.Amount, currency = p.Currency, payee = p.Payee }),
        };
        if (!_faults.On("noIdempotencyKey")) req.Headers.Add("Idempotency-Key", p.Id.ToString());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_bankTimeout);
        try
        {
            using var res = await _bank.SendAsync(req, timeout.Token);
            var code = (int)res.StatusCode;
            if (code is not (200 or 201))
            {
                _log.LogWarning("Bank answered {Status} for {PaymentId}", code, p.Id);
                return ("bank-error", null);
            }
            var replayed = false;
            try
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("id", out var id) && id.TryGetGuid(out var tid)) transferId = tid;
                replayed = doc.RootElement.TryGetProperty("replayed", out var rp) && rp.ValueKind == JsonValueKind.True;
            }
            catch (JsonException) { }
            return (code == 200 && replayed ? "replayed" : "paid", transferId);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Bank did not answer {PaymentId} within {Ms} ms", p.Id, _bankTimeout.TotalMilliseconds);
            return ("bank-timeout", null);
        }
        catch (HttpRequestException e)
        {
            _log.LogWarning("Bank call for {PaymentId} failed: {Why}", p.Id, e.Message);
            return ("bank-error", null);
        }
    }

    public void Dispose() => _sqs.Dispose();
}

/// Runs `HandleOne` in a loop. The receive itself waits, so an idle queue is not a busy loop.
public sealed class SenderWorker(BankAdapter adapter, ILogger<SenderWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await adapter.HandleOne(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                log.LogError("Receive failed: {Why}", e.Message);
                try { await Task.Delay(1000, stop); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
