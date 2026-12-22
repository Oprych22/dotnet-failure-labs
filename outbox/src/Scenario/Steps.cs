using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SQS;
using OpenTelemetry;

namespace Lab.Scenario;

/// What a step answers the page: what happened, every call in order, the trace and the code that decided it.
public sealed record StepResult(string Said, IReadOnlyList<Call> Calls,
    [property: JsonPropertyName("trace_id")] string TraceId, IReadOnlyList<string> Code);

public sealed class StepFailed(string why) : Exception(why);

/// The queue names, and the step deadline (tests shorten it). In the lab: payments, payments-dlq, 20 s.
public sealed record StepOptions(string Queue = "payments", string Dlq = "payments-dlq", TimeSpan? Deadline = null);

/// The scenario plays the client for each step on the lab page, and reads the three places that must agree: the
/// payment at the API, the messages on the queues, the transfers at the bank. One step runs at a time, and every step
/// but `reset` starts from the same clean state, so any step can run alone and in any order.
public sealed class Steps(HttpClient http, IAmazonSQS sqs, ILogger<Steps> log, StepOptions? options = null)
{
    public static readonly ActivitySource Source = new("scenario");

    public const string Api = "http://api:8080";
    public const string Relay = "http://relay:8080";
    public const string Sender = "http://sender:8080";
    public const string Bank = "http://bank:8080";

    /// How long the client waits for the API's answer. The API's answerLost waits 3 s, past it.
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(1.5);
    /// Waits read again every 250 ms until their condition holds or the deadline passes.
    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan StepDeadline = TimeSpan.FromSeconds(20);

    private readonly StepOptions _options = options ?? new StepOptions();
    private TimeSpan Deadline => _options.Deadline ?? StepDeadline;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<string, string> _queueUrls = [];

    public DateTimeOffset? LastStep { get; private set; }

    public static readonly string[] Ids =
    [
        "dual-write", "outbox", "queue-down", "client-retry", "racing-retries", "relay-dies", "bank-slow-no-key",
        "bank-slow", "poison", "reset",
    ];

    /// The client's patience in racing-retries: longer than holdBeforeCommit's 3 s, so the first call gets its answer.
    public static readonly TimeSpan RacingClientTimeout = TimeSpan.FromSeconds(10);
    /// poison waits for three receives 5 s apart and the move to the DLQ on the next receive.
    public static readonly TimeSpan PoisonDeadline = TimeSpan.FromSeconds(45);
    /// The payee the bank refuses in poison.
    public const string BrokenPayee = "Broken Ltd";

    /// Each step's own payee, so reads never mix steps.
    public static string PayeeOf(string step) => step == "poison" ? BrokenPayee : $"Supplier {step}";

    public async Task<StepResult> Run(string id)
    {
        await _one.WaitAsync();
        try
        {
            LastStep = DateTimeOffset.UtcNow;
            string? notClean = null;
            if (id != "reset")
            {
                try
                {
                    await Clean(null);
                }
                catch (Exception e)
                {
                    notClean = e.Message;
                }
            }
            using var activity = Source.StartActivity($"step {id}");
            var rec = new Recorder(http);
            string said;
            try
            {
                said = notClean == null ? await Do(id, rec) : throw new StepFailed($"could not start clean: {notClean}");
            }
            catch (Exception e)
            {
                said = $"The step stopped: {e.Message}";
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            }
            log.LogInformation("Step {Step}: {Said}", id, said);
            return new StepResult(said, rec.Calls, activity?.TraceId.ToHexString() ?? "", Links.For(id));
        }
        finally
        {
            _one.Release();
        }
    }

    private Task<string> Do(string id, Recorder rec) => id switch
    {
        "dual-write" => DualWrite(rec),
        "outbox" => Outbox(rec),
        "queue-down" => QueueDown(rec),
        "client-retry" => ClientRetry(rec),
        "racing-retries" => RacingRetries(rec),
        "relay-dies" => RelayDies(rec),
        "bank-slow-no-key" => BankSlow(rec, "bank-slow-no-key", withKey: false),
        "bank-slow" => BankSlow(rec, "bank-slow", withKey: true),
        "poison" => Poison(rec),
        "reset" => Reset(rec),
        _ => throw new StepFailed($"no step {id}"),
    };

    // -- the steps, in the page's order

    private async Task<string> DualWrite(Recorder rec)
    {
        var payee = PayeeOf("dual-write");
        var answer = await WithFaults(rec, "api", new { publishFails = true },
            () => rec.Json(HttpMethod.Post, $"{Api}/payments/dual-write", new { amount = 120.00m, currency = "GBP", payee }));
        var seen = await Look(rec, null, payee);
        var lost = seen.Payments > 0 && seen.Visible + seen.InFlight == 0 && seen.Transfers == 0;
        return $"The API answered {answer.Status}{Error(answer)}. " +
               (seen.Payments == 0
                   ? "No payment was saved for " + payee
                   : $"Yet {Count(seen.Payments, "payment")} for {payee} is saved, status {seen.Status}") +
               $"; the queue holds {Count(seen.Visible, "message")} ({seen.InFlight} in flight) and the bank has " +
               $"{Count(seen.Transfers, "transfer")}" + (lost ? ": nothing will ever send it." : ".");
    }

    private async Task<string> Outbox(Recorder rec)
    {
        var payee = PayeeOf("outbox");
        var created = await Pay(rec, "outbox-1", payee, 75.00m);
        Expect(created, 201, "the API did not take the payment");
        var id = Guid.Parse(created.Field("id"));
        await UntilDeliveries(rec, id, "the sender's delivery marked paid", d => d.Any(x => x.Outcome == "paid"));
        await UntilQueuesEmpty(rec);
        var row = await OutboxRow(rec, id);
        var seen = await Look(rec, id, payee);
        // Both rows take created_at from now(), the time their transaction started: equal times, one transaction.
        var together = seen.Created == row.Created
            ? $"the payment and its outbox row carry the same created_at ({row.Created:HH:mm:ss.ffffff}): one transaction"
            : $"the payment's created_at ({seen.Created:HH:mm:ss.ffffff}) and its outbox row's " +
              $"({row.Created:HH:mm:ss.ffffff}) differ";
        return $"The API answered {created.Status} with status {created.Field("status")}; {together}. The row waited " +
               $"{Waited(row)} before the relay published it. " + SenderSaid(seen) +
               $"; the bank has {Count(seen.Transfers, "transfer")}. The API reads {seen.Status}; {QueuesSaid(seen)}.";
    }

    private async Task<string> QueueDown(Recorder rec)
    {
        var payee = PayeeOf("queue-down");
        const int downFor = 4;
        var downFrom = DateTimeOffset.UtcNow;
        return await WithFaults(rec, "relay", new { queueDown = downFor }, async () =>
        {
            var clock = Stopwatch.StartNew();
            var created = await Pay(rec, "queue-down-1", payee, 90.00m);
            var answeredIn = clock.Elapsed;
            Expect(created, 201, "the API did not take the payment");
            var id = Guid.Parse(created.Field("id"));
            var before = await OutboxRow(rec, id);
            var age = DateTimeOffset.UtcNow - before.Created;
            await UntilDeliveries(rec, id, "the sender's delivery marked paid", d => d.Any(x => x.Outcome == "paid"));
            await UntilQueuesEmpty(rec);
            var after = await OutboxRow(rec, id);
            var seen = await Look(rec, id, payee);
            // The relay's outage starts at its first poll after the fault was set, so it is over no sooner than
            // downFor seconds after the scenario set it (the same host's clock as the database's).
            var sinceDown = after.Published is { } p ? p - downFrom : (TimeSpan?)null;
            var when = sinceDown switch
            {
                null => "",
                var t when t >= TimeSpan.FromSeconds(downFor) =>
                    $" ({Secs(t.Value)} after the queue went down for {downFor} s): once it was back",
                var t => $" ({Secs(t.Value)} after the queue went down for {downFor} s): before the outage was over",
            };
            return $"With the queue down, the API answered {created.Status} in {Secs(answeredIn)}. Right after, the " +
                   $"outbox row was {(before.Published == null ? "not yet published" : "already published")} " +
                   $"({Secs(age < TimeSpan.Zero ? TimeSpan.Zero : age)} old). The relay published " +
                   $"it {Waited(after)} after it was written{when}. The bank has " +
                   $"{Count(seen.Transfers, "transfer")} ({Outcomes(seen)}).";
        });
    }

    private async Task<string> ClientRetry(Recorder rec)
    {
        var payee = PayeeOf("client-retry");
        const string key = "client-retry-1";
        var (first, retry, other) = await WithFaults(rec, "api", new { answerLost = true }, async () =>
        {
            int firstStatus;
            try
            {
                firstStatus = (await Pay(rec, key, payee, 250.00m, ClientTimeout)).Status;
            }
            catch (TaskCanceledException)
            {
                firstStatus = 0; // no answer within the client's timeout; the call shows status 0
            }
            var again = await Pay(rec, key, payee, 250.00m);
            var changed = await Pay(rec, key, payee, 260.00m);
            return (firstStatus, again, changed);
        });
        Expect(retry, 201, "the retry was not answered 201");
        var id = Guid.Parse(retry.Field("id"));
        await UntilDeliveries(rec, id, "the sender's delivery marked paid", d => d.Any(x => x.Outcome == "paid"));
        await UntilQueuesEmpty(rec);
        var seen = await Look(rec, null, payee);
        return (first == 0
                   ? $"The first call got no answer within {Secs(ClientTimeout)} (status 0). "
                   : $"The first call was answered {first}. ") +
               $"The retry with the same key: {retry.Status}, Idempotent-Replayed {Replayed(retry)}, payment {id}" +
               (seen.Id == id ? ", the one the API saved." : $"; the API saved {seen.Id}.") +
               $" The same key with 260 instead of 250: {other.Status}{Error(other)}. The API holds " +
               $"{Count(seen.Payments, "payment")} for {payee}; the bank has {Count(seen.Transfers, "transfer")}.";
    }

    private async Task<string> RacingRetries(Recorder rec)
    {
        var payee = PayeeOf("racing-retries");
        const string key = "racing-retries-1";
        var (first, firstTook, keyState, second) = await WithFaults(rec, "api", new { holdBeforeCommit = true }, async () =>
        {
            var clock = Stopwatch.StartNew();
            var firstCall = Pay(rec, key, payee, 310.00m, RacingClientTimeout);
            try
            {
                var state = "";
                await Until(rec, $"the key {key} in_progress", async () =>
                {
                    var read = await rec.Json(HttpMethod.Get, $"{Api}/lab/idempotency/{key}");
                    state = read.Status == 200 ? read.Field("status") : $"no key ({read.Status})";
                    return state == "in_progress" || firstCall.IsCompleted;
                }, Deadline, () => state);
                var secondAnswer = await Pay(rec, key, payee, 310.00m, RacingClientTimeout);
                var firstAnswer = await firstCall;
                return (firstAnswer, clock.Elapsed, state, secondAnswer);
            }
            catch
            {
                // Let the first call finish before the step answers, so it never writes into a finished step.
                try { await firstCall; } catch (Exception) { }
                throw;
            }
        });
        Expect(first, 201, "the first call was not answered 201");
        var id = Guid.Parse(first.Field("id"));
        await UntilDeliveries(rec, id, "the sender's delivery marked paid", d => d.Any(x => x.Outcome == "paid"));
        await UntilQueuesEmpty(rec);
        var seen = await Look(rec, null, payee);
        return $"The first call stored the key; the key then read {keyState}. The second call with the same key, " +
               $"sent then: {second.Status}{Error(second)}. The first answered {first.Status} after {Secs(firstTook)}, " +
               $"payment {id}" + (seen.Id == id ? ", the one the API saved" : $"; the API saved {seen.Id}") +
               $". The API holds {Count(seen.Payments, "payment")} for {payee}; the bank has " +
               $"{Count(seen.Transfers, "transfer")}.";
    }

    private async Task<string> RelayDies(Recorder rec)
    {
        var payee = PayeeOf("relay-dies");
        var (created, row) = await WithFaults(rec, "relay", new { dieAfterSend = 1 }, async () =>
        {
            var answer = await Pay(rec, "relay-dies-1", payee, 140.00m);
            Expect(answer, 201, "the API did not take the payment");
            var id = Guid.Parse(answer.Field("id"));
            await UntilDeliveries(rec, id, "deliveries paid and duplicate",
                d => d.Any(x => x.Outcome == "paid") && d.Any(x => x.Outcome == "duplicate"));
            return (answer, await UntilMarked(rec, id));
        });
        var id = Guid.Parse(created.Field("id"));
        await UntilQueuesEmpty(rec);
        var seen = await Look(rec, id, payee);
        // A copy the relay sent again arrives as a new message (receive count 1); SQS showing one message again
        // would count up instead.
        var copies = seen.Deliveries.Count(d => d.ReceiveCount == 1);
        return $"The API answered {created.Status}. The relay was set to die once after a send, before marking the " +
               $"row; it marked it {Waited(row)} after it was written. The sender received " +
               $"{Count(copies, "separate message")} for the one payment ({Outcomes(seen)})" +
               (seen.Deliveries.Any(d => d.Outcome == "duplicate") ? ": its inbox knew the payment and dropped the copy" : "") +
               $". The bank has {Count(seen.Transfers, "transfer")}; {QueuesSaid(seen)}.";
    }

    /// bank-slow-no-key and bank-slow: the bank answers the first call after 3 s, past the sender's 2 s; SQS shows the
    /// message again after its 5 s visibility timeout and the sender calls again, with or without the key.
    private async Task<string> BankSlow(Recorder rec, string step, bool withKey)
    {
        var payee = PayeeOf(step);
        Task<(Answer, IReadOnlyList<Delivery>)> Faulted() => withKey
            ? PayAndWait(rec, step, payee)
            : WithFaults(rec, "sender", new { noIdempotencyKey = true }, () => PayAndWait(rec, step, payee));
        var (created, _) = await WithFaults(rec, "bank", new { slow = 1 }, Faulted);
        var id = Guid.Parse(created.Field("id"));
        await UntilQueuesEmpty(rec);
        var seen = await Look(rec, id, payee);
        var again = seen.Deliveries.Count >= 2
            ? $"; {Secs(seen.Deliveries[1].At - seen.Deliveries[0].At)} between the first two as the sender recorded them"
            : "";
        var twice = seen.Transfers > 1 ? ": the money moved twice" : seen.Transfers == 1 ? ": the money moved once" : "";
        return $"The API answered {created.Status}. The bank was slow once and the sender called it " +
               $"{(withKey ? "with" : "without")} an Idempotency-Key. The sender's deliveries: " +
               string.Join(", ", seen.Deliveries.Select(d => $"{d.Outcome} (receive {d.ReceiveCount})")) + again +
               $". The bank has {Count(seen.Transfers, "transfer")} for the payment{twice}; {QueuesSaid(seen)}.";
    }

    private async Task<(Answer, IReadOnlyList<Delivery>)> PayAndWait(Recorder rec, string step, string payee)
    {
        var created = await Pay(rec, $"{step}-1", payee, 180.00m);
        Expect(created, 201, "the API did not take the payment");
        var id = Guid.Parse(created.Field("id"));
        var transfers = 0;
        IReadOnlyList<Delivery> seen = [];
        var second = step == "bank-slow" ? "replayed" : "paid";
        var want = step == "bank-slow" ? 1 : 2;
        // The story is complete when the second call was answered and the bank shows its transfers.
        await Until(rec, $"deliveries bank-timeout then {second}, and {Count(want, "transfer")} at the bank", async () =>
        {
            seen = await Deliveries(rec, id);
            transfers = await Transfers(rec, id);
            return seen.Count >= 2 && seen[0].Outcome == "bank-timeout" && seen.Any(d => d.Outcome == second) &&
                   transfers >= want;
        }, Deadline, () => $"{DeliveriesSaid(seen)}; {Count(transfers, "transfer")}");
        return (created, seen);
    }

    private async Task<string> Poison(Recorder rec)
    {
        var payee = PayeeOf("poison");
        var deadline = _options.Deadline ?? PoisonDeadline;
        var created = await WithFaults(rec, "bank", new { failPayee = payee }, async () =>
        {
            var answer = await Pay(rec, "poison-1", payee, 66.00m);
            Expect(answer, 201, "the API did not take the payment");
            await UntilQueuesEmpty(rec, dlq: 1, deadline);
            return answer;
        });
        var id = Guid.Parse(created.Field("id"));
        var seen = await Look(rec, id, payee);
        var counts = string.Join(", ", seen.Deliveries.Select(d => d.ReceiveCount));
        return $"The API answered {created.Status}. With the bank refusing {payee}, the sender's " +
               $"{Outcomes(seen)}; receive counts {counts}. Then {_options.Dlq} holds {Count(seen.DlqVisible, "message")}" +
               $" and {_options.Queue} {seen.Visible} ({seen.InFlight} in flight). The bank has " +
               $"{Count(seen.Transfers, "transfer")}; the API reads {seen.Status}.";
    }

    private async Task<string> Reset(Recorder rec)
    {
        await Clean(rec);
        var http = rec.Calls.Where(c => c.To != "sqs").Select(c => $"{c.To} {c.Status}").ToList();
        var purged = rec.Calls.Where(c => c.To == "sqs").Select(c => c.Path.Split(' ')[0].TrimStart('/')).ToList();
        // The closing reads: every step's payee, and both queues.
        var left = new List<string>();
        foreach (var step in Ids.Where(s => s != "reset"))
        {
            var payee = PayeeOf(step);
            var read = await rec.Json(HttpMethod.Get, $"{Api}/lab/payments?payee={Uri.EscapeDataString(payee)}");
            Expect(read, 200, "could not read the API's payments");
            if (read.Rows.Count > 0)
                left.Add($"{Count(read.Rows.Count, "payment")} for {payee}");
        }
        var main = await Depth(rec, _options.Queue);
        var dlq = await Depth(rec, _options.Dlq);
        return $"The api, sender and bank emptied their tables and every service cleared its faults " +
               $"({string.Join(", ", http)}); {string.Join(" and ", purged)} were purged. Afterwards " +
               (left.Count == 0 ? "no step's payee has a payment" : string.Join(", ", left)) +
               $"; {_options.Queue} {main.Visible} visible, {main.InFlight} in flight; {_options.Dlq} {dlq.Visible} " +
               $"visible, {dlq.InFlight} in flight.";
    }

    // -- the moves the steps are made of

    /// The same clean-up for every step: api, sender and bank empty their own tables and clear their faults, the relay
    /// clears its faults, both queues are purged. Quiet (rec null) before a step: not in its calls and not in its trace.
    private async Task Clean(Recorder? rec)
    {
        using var suppressed = rec == null ? SuppressInstrumentationScope.Begin() : null;
        if (rec == null)
            Activity.Current = null; // only inside this method: the step's trace starts after it
        (HttpMethod Method, string Url)[] calls =
        [
            (HttpMethod.Post, $"{Api}/lab/reset"), (HttpMethod.Post, $"{Sender}/lab/reset"),
            (HttpMethod.Post, $"{Bank}/lab/reset"), (HttpMethod.Delete, $"{Relay}/lab/faults"),
        ];
        foreach (var (method, url) in calls)
        {
            int status;
            if (rec != null)
                status = (await rec.Json(method, url)).Status;
            else
            {
                using var response = await http.SendAsync(new HttpRequestMessage(method, url));
                status = (int)response.StatusCode;
            }
            if (status != 200)
                throw new StepFailed($"{method} {url} answered {status}");
        }
        foreach (var queue in new[] { _options.Queue, _options.Dlq })
        {
            var url = await QueueUrl(queue);
            if (rec == null)
                await sqs.PurgeQueueAsync(url);
            else
                await rec.Sqs("PurgeQueue", queue, new { QueueUrl = url }, () => sqs.PurgeQueueAsync(url), _ => new { });
        }
    }

    /// Sets faults on one service, runs the body, and clears them whatever happens (also after a deadline, and when
    /// setting them failed half way).
    private async Task<T> WithFaults<T>(Recorder rec, string service, object faults, Func<Task<T>> body)
    {
        try
        {
            Expect(await rec.Json(HttpMethod.Post, $"http://{service}:8080/lab/faults", faults), 200,
                $"could not set the fault on {service}");
            return await body();
        }
        finally
        {
            try
            {
                await rec.Json(HttpMethod.Delete, $"http://{service}:8080/lab/faults");
            }
            catch (Exception e)
            {
                log.LogWarning("Could not clear the faults on {Service}: {Why}", service, e.Message);
            }
        }
    }

    /// Reads with `done` every 250 ms until it holds; only the last read stays in the calls. On the deadline the step
    /// stops, saying what it waited for and what the last read saw (`saw`).
    public async Task<TimeSpan> Until(Recorder rec, string what, Func<Task<bool>> done, TimeSpan deadline,
        Func<string>? saw = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            int mark;
            lock (rec.Calls)
                mark = rec.Calls.Count;
            if (await done())
                return clock.Elapsed;
            if (clock.Elapsed + PollEvery > deadline)
                throw new StepFailed($"did not see {what} within {deadline.TotalSeconds:0.#} s" +
                                     (saw == null ? "" : $"; the last read saw {saw()}"));
            lock (rec.Calls)
                rec.Calls.RemoveRange(mark, rec.Calls.Count - mark);
            await Task.Delay(PollEvery);
        }
    }

    private Task<Answer> Pay(Recorder rec, string key, string payee, decimal amount, TimeSpan? timeout = null) =>
        rec.Json(HttpMethod.Post, $"{Api}/payments", new { amount, currency = "GBP", payee },
            new Dictionary<string, string> { ["Idempotency-Key"] = key }, timeout ?? RacingClientTimeout);

    /// Waits until the sender's deliveries of the payment show what the step's story needs.
    private async Task UntilDeliveries(Recorder rec, Guid payment, string what, Func<IReadOnlyList<Delivery>, bool> done)
    {
        IReadOnlyList<Delivery> seen = [];
        await Until(rec, what, async () =>
        {
            seen = await Deliveries(rec, payment);
            return done(seen);
        }, Deadline, () => DeliveriesSaid(seen));
    }

    /// Waits until payments shows 0 visible and 0 in flight, and the DLQ `dlq` visible and 0 in flight: nothing is left
    /// running into the next step.
    private async Task UntilQueuesEmpty(Recorder rec, int dlq = 0, TimeSpan? deadline = null)
    {
        var depths = "";
        await Until(rec, dlq == 0 ? "both queues empty" : $"{_options.Queue} empty and {Count(dlq, "message")} on {_options.Dlq}", async () =>
        {
            var main = await Depth(rec, _options.Queue);
            var dead = await Depth(rec, _options.Dlq);
            depths = $"{_options.Queue} {main.Visible} visible, {main.InFlight} in flight; {_options.Dlq} {dead.Visible} " +
                     $"visible, {dead.InFlight} in flight";
            return main is (0, 0) && dead == (dlq, 0);
        }, deadline ?? Deadline, () => depths);
    }

    /// One receive of a message by the sender, as it recorded it: the outcome, SQS's receive count, when.
    private sealed record Delivery(string Outcome, int ReceiveCount, DateTimeOffset At);

    private async Task<IReadOnlyList<Delivery>> Deliveries(Recorder rec, Guid payment)
    {
        var answer = await rec.Json(HttpMethod.Get, $"{Sender}/lab/deliveries?payment={payment}");
        Expect(answer, 200, "could not read the sender's deliveries");
        return answer.Rows.Select(r => new Delivery(r.GetProperty("outcome").GetString()!,
            r.GetProperty("receive_count").GetInt32(), r.GetProperty("at").GetDateTimeOffset())).ToList();
    }

    private async Task<int> Transfers(Recorder rec, Guid payment)
    {
        var atBank = await rec.Json(HttpMethod.Get, $"{Bank}/transfers?payment_ref={payment}");
        Expect(atBank, 200, "could not read the bank's transfers");
        return atBank.Rows.Count;
    }

    private sealed record Row(DateTimeOffset Created, DateTimeOffset? Published);

    private static async Task<Row> OutboxRow(Recorder rec, Guid payment)
    {
        var answer = await rec.Json(HttpMethod.Get, $"{Api}/lab/outbox?payment={payment}");
        Expect(answer, 200, "could not read the outbox");
        var row = answer.Rows.FirstOrDefault();
        if (row.ValueKind != JsonValueKind.Object)
            throw new StepFailed($"the outbox has no row for {payment}");
        var published = row.GetProperty("published_at");
        return new Row(row.GetProperty("created_at").GetDateTimeOffset(),
            published.ValueKind == JsonValueKind.Null ? null : published.GetDateTimeOffset());
    }

    private async Task<string> QueueUrl(string queue)
    {
        if (!_queueUrls.TryGetValue(queue, out var url))
            _queueUrls[queue] = url = (await sqs.GetQueueUrlAsync(queue)).QueueUrl;
        return url;
    }

    private async Task<(int Visible, int InFlight)> Depth(Recorder rec, string queue)
    {
        var url = await QueueUrl(queue);
        string[] names = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"];
        return await rec.Sqs("GetQueueAttributes", queue, new { QueueUrl = url, AttributeNames = names }, async () =>
        {
            var a = (await sqs.GetQueueAttributesAsync(url, [.. names])).Attributes;
            return (int.Parse(a[names[0]]), int.Parse(a[names[1]]));
        }, d => new { ApproximateNumberOfMessages = d.Item1, ApproximateNumberOfMessagesNotVisible = d.Item2 });
    }

    /// What the three places hold at the end of a step (and when the API created the payment).
    private sealed record Seen(Guid? Id, string? Status, DateTimeOffset? Created, int Payments, int Visible, int InFlight,
        int DlqVisible, int DlqInFlight, int Transfers, IReadOnlyList<Delivery> Deliveries);

    /// The closing reads: the payment at the API (by payee, and by id once known), both queues, the bank's transfers
    /// for it, the sender's deliveries of it.
    private async Task<Seen> Look(Recorder rec, Guid? payment, string payee)
    {
        var byPayee = await rec.Json(HttpMethod.Get, $"{Api}/lab/payments?payee={Uri.EscapeDataString(payee)}");
        Expect(byPayee, 200, "could not read the API's payments");
        var id = payment ?? byPayee.Rows.Select(r => (Guid?)r.GetProperty("id").GetGuid()).FirstOrDefault();
        var created = byPayee.Rows.Where(r => r.GetProperty("id").GetGuid() == id)
            .Select(r => (DateTimeOffset?)r.GetProperty("created_at").GetDateTimeOffset()).FirstOrDefault();
        string? status = null;
        if (id != null)
        {
            var one = await rec.Json(HttpMethod.Get, $"{Api}/payments/{id}");
            status = one.Status == 200 ? one.Field("status") : $"not found ({one.Status})";
        }
        var main = await Depth(rec, _options.Queue);
        var dlq = await Depth(rec, _options.Dlq);
        var transfers = 0;
        IReadOnlyList<Delivery> deliveries = [];
        if (id != null)
        {
            transfers = await Transfers(rec, id.Value);
            deliveries = await Deliveries(rec, id.Value);
        }
        return new Seen(id, status, created, byPayee.Rows.Count, main.Visible, main.InFlight, dlq.Visible, dlq.InFlight,
            transfers, deliveries);
    }

    // -- words

    private static string Count(int n, string thing) => $"{n} {thing}{(n == 1 ? "" : "s")}";

    private static string Secs(TimeSpan t) =>
        t < TimeSpan.FromSeconds(1) ? $"{t.TotalMilliseconds:0} ms" : $"{t.TotalSeconds:0.0#} s";

    private static string Waited(Row row) =>
        row.Published is { } p ? Secs(p - row.Created) : "and is still waiting";

    private static string DeliveriesSaid(IReadOnlyList<Delivery> deliveries) =>
        deliveries.Count == 0 ? "no delivery" : $"deliveries: {string.Join(", ", deliveries.Select(d => d.Outcome))}";

    private static string Outcomes(Seen seen) => DeliveriesSaid(seen.Deliveries);

    /// Whether the sender took the payment off the queue and called the bank, from its deliveries.
    private static string SenderSaid(Seen seen) =>
        seen.Deliveries.Count == 0
            ? "The sender has no delivery of it"
            : seen.Deliveries.Any(d => d.Outcome is "paid" or "replayed" or "bank-timeout" or "bank-error")
                ? $"The sender received it and called the bank ({Outcomes(seen)})"
                : $"The sender received it ({Outcomes(seen)})";

    private string QueuesSaid(Seen seen) =>
        seen is { Visible: 0, InFlight: 0, DlqVisible: 0, DlqInFlight: 0 }
            ? "both queues are empty"
            : $"{_options.Queue} holds {seen.Visible} ({seen.InFlight} in flight), {_options.Dlq} {seen.DlqVisible} " +
              $"({seen.DlqInFlight} in flight)";

    private static string Replayed(Answer answer) =>
        answer.Headers.TryGetValue("Idempotent-Replayed", out var r) ? r : "absent";

    private static string Error(Answer answer) =>
        answer.Field("error") is { Length: > 0 } e ? $" (\"{e}\")" : "";

    /// The outbox row once the relay has marked it: a duplicate can be handled before that mark commits.
    private async Task<Row> UntilMarked(Recorder rec, Guid payment)
    {
        var row = await OutboxRow(rec, payment);
        await Until(rec, "the relay marking the outbox row", async () =>
        {
            row = await OutboxRow(rec, payment);
            return row.Published != null;
        }, Deadline, () => row.Published == null ? "the row not yet marked" : "the row marked");
        return row;
    }

    private static void Expect(Answer answer, int status, string why)
    {
        if (answer.Status != status)
            throw new StepFailed($"{why}: {answer.Status}{Error(answer)}, not {status}");
    }
}
