using System.Diagnostics;
using System.Text.Json.Serialization;
using OpenTelemetry;

namespace Lab.Scenario;

/// What a step answers the page: what happened, every call in order, the trace and the code that decided it.
public sealed record StepResult(string Said, IReadOnlyList<Call> Calls,
    [property: JsonPropertyName("trace_id")] string TraceId, IReadOnlyList<string> Code);

public sealed class StepFailed(string why) : Exception(why);

/// The step deadline (tests shorten it). In the lab: 20 s.
public sealed record StepOptions(TimeSpan? Deadline = null);

/// The scenario plays acme's client for each step on the lab page: it sends payments through the gateway, makes Fraud
/// slow or failing (Toxiproxy, Fraud's faults), and reads what each part counted. One step runs at a time, and every
/// step but `reset` starts from the same clean state, so any step can run alone and in any order.
public sealed class Steps(HttpClient http, ILogger<Steps> log, StepOptions? options = null)
{
    public static readonly ActivitySource Source = new("scenario");

    public const string Gateway = "http://gateway:8080";
    public const string Payments = "http://payments:8080";
    public const string Fraud = "http://fraud:8080";
    public const string Toxiproxy = "http://toxiproxy:8474";
    /// The proxy between Payments and Fraud (toxiproxy/toxiproxy.json).
    public const string FraudProxy = "fraud";

    /// acme's API key: the gateway's `standard` plan.
    public const string Key = "acme";
    public const string Payee = "Supplier Ltd";
    /// A payment Fraud checks (£100 or more) and one it does not.
    public const decimal Large = 500m;
    public const decimal Small = 50m;
    /// The burst in no-timeout and timeout: Payments' capacity.
    public const int Ten = 10;
    /// The latency toxic of no-timeout and timeout: Fraud's answer is held 30 s.
    public const int SlowFraudMs = 30_000;
    /// The latency toxic of bulkhead: Fraud's answer is held half a second.
    public const int BulkheadFraudMs = 500;
    /// Payments' breaker (Pipelines.cs): it opens on the fifth failure in a row and stays open 5 s. The breaker step
    /// sends its trial call 250 ms after the break.
    public const int BreakerOpensAt = 5;
    public static readonly TimeSpan BreakerBreak = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan BreakMargin = TimeSpan.FromMilliseconds(250);
    /// retry-storm's naive client: up to 3 attempts per payment on a 503, 200 ms apart, ignoring Retry-After.
    public const int ClientAttempts = 3;
    public static readonly TimeSpan ClientRetryDelay = TimeSpan.FromMilliseconds(200);
    /// rate-limit: the trial plan's two keys, and how many payments each sends at once.
    public const string Noisy = "noisy-trial";
    public const string Quiet = "quiet-trial";
    public const int NoisyBurst = 20;
    public const int QuietBurst = 2;
    /// Waited on top of the gateway's Retry-After: a trial token came back 1.10 to 1.14 s after the bucket was made, a
    /// little later than `Retry-After: 1` (README "What the gateway did").
    public static readonly TimeSpan RetryAfterMargin = TimeSpan.FromMilliseconds(250);
    /// bulkhead: seven payments Fraud checks and three it does not, ten in all (Payments' capacity).
    public const int BulkheadLarge = 7;
    public const int BulkheadSmall = 3;

    /// How long the client waits for a payment's answer.
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(10);
    /// The client's patience for no-timeout's ten held payments: longer than it takes to fill Payments and cut them off.
    public static readonly TimeSpan HeldPatience = TimeSpan.FromSeconds(40);
    /// Waits read again every 250 ms until their condition holds or the deadline passes.
    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan StepDeadline = TimeSpan.FromSeconds(20);

    private readonly StepOptions _options = options ?? new StepOptions();
    private TimeSpan Deadline => _options.Deadline ?? StepDeadline;
    private readonly SemaphoreSlim _one = new(1, 1);
    /// What a step's `finally` could not undo (a toxic or a fault left behind), added to its `said`. One step at a time.
    private readonly List<string> _notUndone = [];

    public DateTimeOffset? LastStep { get; private set; }

    public static readonly string[] Ids =
        ["healthy", "no-timeout", "timeout", "retry", "breaker", "retry-storm", "rate-limit", "bulkhead", "reset"];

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
            _notUndone.Clear();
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
            if (_notUndone.Count > 0)
                said += $" The clean-up failed: {string.Join("; ", _notUndone)}.";
            log.LogInformation("Step {Step}: {Said}", id, said);
            List<Call> calls;
            lock (rec.Calls)
                calls = [.. rec.Calls];
            return new StepResult(said, calls, activity?.TraceId.ToHexString() ?? "", Links.For(id));
        }
        finally
        {
            _one.Release();
        }
    }

    private Task<string> Do(string id, Recorder rec) => id switch
    {
        "healthy" => Healthy(rec),
        "no-timeout" => NoTimeout(rec),
        "timeout" => WithTimeout(rec),
        "retry" => Retry(rec),
        "breaker" => Breaker(rec),
        "retry-storm" => RetryStorm(rec),
        "rate-limit" => RateLimit(rec),
        "bulkhead" => Bulkhead(rec),
        "reset" => Reset(rec),
        _ => throw new StepFailed($"no step {id}"),
    };

    // -- the steps, in the page's order

    private static async Task<string> Healthy(Recorder rec)
    {
        var large = await Pay(rec, Large, "timeout");
        var small = await Pay(rec, Small, "timeout");
        var seen = await Look(rec);
        var path = large.Field("verdict") == "ok"
            ? "went through the gateway, Payments, Toxiproxy and Fraud"
            : "did not get a verdict from Fraud";
        return $"The £500 payment {path}: {Said(large)}. The £50 payment: {Said(small)}. {SeenSaid(seen)}";
    }

    private async Task<string> NoTimeout(Recorder rec)
    {
        Task<Answer[]>? held = null;
        try
        {
            return await WithToxic(rec, SlowFraudMs, async () =>
            {
                var clock = Stopwatch.StartNew();
                var burst = Burst(Ten, _ => Pay(rec, Large, "none", HeldPatience));
                held = burst;
                var inflight = 0;
                await Until(rec, $"{Ten} payments in flight at Payments", async poll =>
                {
                    inflight = await InFlight(poll);
                    return inflight >= Ten || burst.IsCompleted;
                }, Deadline, () => $"{inflight} in flight");
                if (inflight < Ten)
                    throw new StepFailed($"the ten payments were answered before {Ten} were in flight: " +
                                         Outcomes(await burst));
                var full = clock.Elapsed;
                var small = await Pay(rec, Small, "none");
                await Disable(rec);
                var ten = await burst;
                var seen = await Look(rec);
                return $"With Fraud's answers held 30 s and no timeout, the ten £500 payments took all of Payments' " +
                       $"capacity: in flight read {inflight} after {Secs(full)}. The £50 payment, which needs no fraud " +
                       $"check, was {(small.Status == 201 ? "accepted" : "refused")}: {Said(small)}. Disabling the proxy ended the ten: {Outcomes(ten)}, " +
                       $"{Range(ten)} after they were sent. {SeenSaid(seen)}";
            });
        }
        finally
        {
            // On the way out the toxic is gone (WithToxic's finally), so held payments answer at once: wait for them,
            // so none is written into a finished step.
            if (held != null)
                await held;
        }
    }

    private Task<string> WithTimeout(Recorder rec) => WithToxic(rec, SlowFraudMs, async () =>
    {
        var ten = await Burst(Ten, _ => Pay(rec, Large, "timeout"));
        var inflight = -1;
        await Until(rec, "no payment in flight at Payments", async poll =>
        {
            inflight = await InFlight(poll);
            return inflight == 0;
        }, Deadline, () => $"{inflight} in flight");
        var small = await Pay(rec, Small, "timeout");
        var seen = await Look(rec);
        return $"With Fraud's answers held 30 s and a 1 s timeout, the ten £500 payments got {Outcomes(ten)}, " +
               $"{Range(ten)} after they were sent. In flight then read {inflight}, and the £50 payment was " +
               $"{Said(small)}. {SeenSaid(seen)}";
    });

    private async Task<string> Retry(Recorder rec)
    {
        const int fail = 2;
        var paid = await WithFraudFault(rec, new { fail }, () => Pay(rec, Large, "retry"));
        var seen = await Look(rec);
        var spent = paid.Field("fraud_ms") is { Length: > 0 } f && double.TryParse(f, out var ms)
            ? $"; Payments spent {Took(ms)} on the fraud check"
            : "";
        var reached = seen.FraudCalls == 0
            ? "No call reached Fraud"
            : $"Fraud counted {Count(seen.FraudCalls, "call")}: the first try and " +
              Count(seen.FraudCalls - 1, "retry", "retries");
        return $"Fraud was set to refuse its next {fail} checks (503). The client sent one £500 payment, pipeline " +
               $"retry: {Said(paid)}{spent}. {reached}. Payments then had {seen.InFlight} in flight.";
    }

    private async Task<string> Breaker(Recorder rec)
    {
        const int six = 6;
        var sinceFifth = new Stopwatch();
        var (sent, opened, fraudCalls) = await WithFraudFault(rec, new { fail = true }, async () =>
        {
            var answers = new List<Answer>();
            for (var i = 1; i <= six; i++)
            {
                answers.Add(await Pay(rec, Large, "breaker"));
                if (i == BreakerOpensAt)
                    sinceFifth.Start(); // the breaker opens on the fifth failure, before its answer comes
            }
            return (answers, await BreakerState(rec), await FraudCount(rec));
        });
        // Polly reads `open` for the whole break and goes half-open only when the next call comes (README "What Polly
        // did"), so there is nothing to poll for: wait out the break, then send the trial call.
        var wait = BreakerBreak + BreakMargin - sinceFifth.Elapsed;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait);
        var waited = sinceFifth.Elapsed;
        var beforeTrial = await BreakerState(rec);
        var trial = await Pay(rec, Large, "breaker");
        var afterTrial = await BreakerState(rec);
        var seen = await Look(rec);
        var first = sent.Take(six - 1).ToList();
        return $"Fraud was set to refuse every check (503). Six £500 payments, one after another, pipeline breaker: " +
               $"the first five got {Outcomes(first)} ({Range(first)}), the sixth {Said(sent[six - 1])}. Fraud had " +
               $"counted {Count(fraudCalls, "call")}, and the breaker read {opened}.{(_notUndone.Count == 0 ? " Fraud's fault was cleared." : "")} " +
               $"{Secs(waited)} after the fifth answer the breaker still read {beforeTrial}; the next payment was the " +
               $"trial call: {Said(trial)}, and the breaker then read {afterTrial}. Fraud counted " +
               $"{Count(seen.FraudCalls, "call")} in all.";
    }

    private async Task<string> RetryStorm(Recorder rec)
    {
        var (a, b) = await WithFraudFault(rec, new { fail = true }, async () =>
        {
            var runA = await Storm(rec, "retry");
            ExpectOk(await rec.Json(HttpMethod.Post, $"{Fraud}/lab/reset"), "could not reset Fraud's count");
            ExpectOk(await rec.Json(HttpMethod.Post, $"{Fraud}/lab/faults", new { fail = true }),
                "could not set the fault on Fraud again");
            var runB = await Storm(rec, "standard");
            return (runA, runB);
        });
        var seen = await Look(rec);
        return $"Fraud was set to refuse every check (503). Run A: ten £500 payments at once, pipeline retry, the client " +
               $"trying each up to {ClientAttempts} times on a 503: {a.Said()}. Fraud was reset (count 0, still " +
               $"failing). Run B, the same with pipeline standard: {b.Said()}. The breaker (standard) then read " +
               $"{seen.Standard}.";
    }

    /// One run of retry-storm: ten payments at once, each by a client that tries again on a 503.
    private sealed record StormRun(Answer[] Last, int Sent, int FraudCalls, TimeSpan Took)
    {
        public string Said() =>
            $"the client sent {Sent} calls for {Ten} payments and finally got {Outcomes(Last)}, in {Secs(Took)}; " +
            $"Fraud counted {Count(FraudCalls, "call")}, {FraudCalls / (double)Ten:0.#} per payment";
    }

    private static async Task<StormRun> Storm(Recorder rec, string pipeline)
    {
        var sent = 0;
        var clock = Stopwatch.StartNew();
        var last = await Burst(Ten, async _ =>
        {
            // A naive client: tries again 200 ms after a 503, whatever Retry-After says.
            for (var attempt = 1; ; attempt++)
            {
                Interlocked.Increment(ref sent);
                var answer = await Pay(rec, Large, pipeline);
                if (answer.Status != 503 || attempt == ClientAttempts)
                    return answer;
                await Task.Delay(ClientRetryDelay);
            }
        });
        var took = clock.Elapsed;
        return new StormRun(last, sent, await FraudCount(rec), took);
    }

    private static async Task<string> RateLimit(Recorder rec)
    {
        var all = await Burst(NoisyBurst + QuietBurst,
            i => Pay(rec, Small, "timeout", key: i < NoisyBurst ? Noisy : Quiet));
        var (noisy, quiet) = (all[..NoisyBurst], all[NoisyBurst..]);
        var after = noisy.Select(a => a.Headers.GetValueOrDefault("Retry-After"))
            .Select(h => int.TryParse(h, out var s) ? s : 0).DefaultIfEmpty(0).Max();
        string more;
        if (after > 0)
        {
            var wait = TimeSpan.FromSeconds(after) + RetryAfterMargin;
            await Task.Delay(wait);
            var next = await Pay(rec, Small, "timeout", key: Noisy);
            more = $"After waiting {Secs(wait)} (the {after} s the gateway gave in Retry-After, and a little more), " +
                   $"noisy sent one more: {Said(next)}.";
        }
        else
            more = "No refusal carried a Retry-After, so noisy did not send again.";
        var refused = noisy.Where(a => a.Status == 429).ToList();
        var fromGateway = refused.Count == 0 ? "" : refused.All(a => a.Field("plan").Length > 0)
            ? $" The {Count(refused.Count, "429")} came in {Range(refused)}, each naming the key's plan: the gateway's " +
              "own refusal, made before it passes a payment on, so none reached Payments."
            : $" The {Count(refused.Count, "429")} came in {Range(refused)}.";
        return $"{Noisy} sent {NoisyBurst} £50 payments at once and {Quiet} sent {QuietBurst}. Noisy got " +
               $"{Outcomes(noisy)}{RetryAfterSaid(noisy)}; quiet got {Outcomes(quiet)}.{fromGateway} {more}";
    }

    private static string RetryAfterSaid(IEnumerable<Answer> answers)
    {
        var values = answers.Where(a => a.Status == 429).Select(a => a.Headers.GetValueOrDefault("Retry-After") ?? "none")
            .Distinct().ToList();
        return values.Count == 0 ? "" : $" (Retry-After {string.Join(", ", values)})";
    }

    private Task<string> Bulkhead(Recorder rec) => WithToxic(rec, BulkheadFraudMs, async () =>
    {
        var ten = await Burst(BulkheadLarge + BulkheadSmall,
            i => Pay(rec, i < BulkheadLarge ? Large : Small, "bulkhead"));
        var (large, small) = (ten[..BulkheadLarge], ten[BulkheadLarge..]);
        var seen = await Look(rec);
        var door = ten.Count(a => a.Field("reason") == "capacity") switch { 0 => "None was", var n => $"{n} were" };
        return $"With Fraud's answers held {BulkheadFraudMs / 1000.0:0.#} s, pipeline bulkhead, {BulkheadLarge} £500 " +
               $"and {BulkheadSmall} £50 payments were sent at once. The £500 ones: {Grouped(large)}. The £50 ones: " +
               $"{Grouped(small)}. {door} refused at the door (capacity). {SeenSaid(seen)}";
    });

    private async Task<string> Reset(Recorder rec)
    {
        await Clean(rec);
        List<string> done;
        lock (rec.Calls)
            done = rec.Calls.Select(c => $"{c.To} {c.Status}").ToList();
        var seen = await Look(rec);
        return $"Toxiproxy and every service were reset ({string.Join(", ", done)}). Afterwards Fraud had counted " +
               $"{Count(seen.FraudCalls, "call")}, the breakers read {seen.Breaker} (breaker) and {seen.Standard} " +
               $"(standard), and {seen.InFlight} in flight at Payments.";
    }

    // -- the moves the steps are made of

    /// The same clean-up for every step: Toxiproxy enables the proxy and drops every toxic (first, so held calls end),
    /// the gateway fills its buckets, Payments waits for in-flight 0 and closes its breakers, Fraud zeroes its count and
    /// clears its faults. Quiet (rec null) before a step: not in its calls and not in its trace.
    private async Task Clean(Recorder? rec)
    {
        using var suppressed = rec == null ? SuppressInstrumentationScope.Begin() : null;
        if (rec == null)
            Activity.Current = null; // only inside this method: the step's trace starts after it
        string[] urls = [$"{Toxiproxy}/reset", $"{Gateway}/lab/reset", $"{Payments}/lab/reset", $"{Fraud}/lab/reset"];
        foreach (var url in urls)
        {
            int status;
            if (rec != null)
                status = (await rec.Json(HttpMethod.Post, url)).Status;
            else
            {
                using var response = await http.PostAsync(url, null);
                status = (int)response.StatusCode;
            }
            if (status is < 200 or > 299)
                throw new StepFailed($"POST {url} answered {status}");
        }
    }

    /// Holds Fraud's answers `ms` with a downstream latency toxic, runs the body, and resets Toxiproxy whatever happens
    /// (also after a deadline, and when adding the toxic failed half way).
    private async Task<T> WithToxic<T>(Recorder rec, int ms, Func<Task<T>> body)
    {
        try
        {
            ExpectOk(await rec.Json(HttpMethod.Post, $"{Toxiproxy}/proxies/{FraudProxy}/toxics",
                    new { name = "latency", type = "latency", stream = "downstream", attributes = new { latency = ms } }),
                "could not add the latency toxic");
            return await body();
        }
        finally
        {
            await Undo(rec, HttpMethod.Post, $"{Toxiproxy}/reset", "could not reset Toxiproxy");
        }
    }

    /// A `finally`'s call that puts things back. It never throws: a failure is logged and added to the step's `said`.
    private async Task Undo(Recorder rec, HttpMethod method, string url, string what)
    {
        string? why;
        try
        {
            var answer = await rec.Json(method, url);
            why = answer.Status is >= 200 and <= 299 ? null : Detail(answer);
        }
        catch (Exception e)
        {
            why = e.Message;
        }
        if (why == null)
            return;
        log.LogWarning("{What}: {Why}", what, why);
        _notUndone.Add($"{what} ({why})");
    }

    /// Disables the proxy: new connections to Fraud are refused and the ones open are closed.
    private static async Task Disable(Recorder rec) =>
        ExpectOk(await rec.Json(HttpMethod.Post, $"{Toxiproxy}/proxies/{FraudProxy}", new { enabled = false }),
            "could not disable the proxy");

    /// Sets faults on Fraud, runs the body, and clears them whatever happens.
    private async Task<T> WithFraudFault<T>(Recorder rec, object faults, Func<Task<T>> body)
    {
        try
        {
            ExpectOk(await rec.Json(HttpMethod.Post, $"{Fraud}/lab/faults", faults), "could not set the fault on Fraud");
            return await body();
        }
        finally
        {
            await Undo(rec, HttpMethod.Delete, $"{Fraud}/lab/faults", "could not clear the faults on Fraud");
        }
    }

    /// Reads with `done` every 250 ms until it holds. Each read goes through a scratch recorder and only the last read
    /// is kept in the calls, so answers of a burst that come in meanwhile are never lost. On the deadline the step
    /// stops, saying what it waited for and what the last read saw (`saw`).
    public static async Task<TimeSpan> Until(Recorder rec, string what, Func<Recorder, Task<bool>> done,
        TimeSpan deadline, Func<string>? saw = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var poll = rec.Scratch();
            bool holds;
            try
            {
                holds = await done(poll);
            }
            catch
            {
                rec.Keep(poll);
                throw;
            }
            if (holds)
            {
                rec.Keep(poll);
                return clock.Elapsed;
            }
            if (clock.Elapsed + PollEvery > deadline)
            {
                rec.Keep(poll);
                throw new StepFailed($"did not see {what} within {deadline.TotalSeconds:0.#} s" +
                                     (saw == null ? "" : $"; the last read saw {saw()}"));
            }
            await Task.Delay(PollEvery);
        }
    }

    /// Sends n calls at once and answers them in the order they were sent; the recorder writes them down in the order
    /// their answers came. A call with no answer comes back as status 0 (the recorder has its error).
    public static Task<Answer[]> Burst(int n, Func<int, Task<Answer>> send) =>
        Task.WhenAll(Enumerable.Range(0, n).Select(async i =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                return await send(i);
            }
            catch (Exception e)
            {
                return new Answer(0, null, e.Message, new Dictionary<string, string>(),
                    Math.Round(clock.Elapsed.TotalMilliseconds, 1));
            }
        }));

    /// A payment through the gateway, with acme's key unless another is given; `pipeline` picks how Payments calls
    /// Fraud.
    private static Task<Answer> Pay(Recorder rec, decimal amount, string pipeline, TimeSpan? timeout = null,
        string key = Key) =>
        rec.Json(HttpMethod.Post, $"{Gateway}/payments", new { amount, currency = "GBP", payee = Payee },
            new Dictionary<string, string> { ["X-Api-Key"] = key, ["Lab-Pipeline"] = pipeline }, timeout ?? ClientTimeout);

    private static async Task<int> InFlight(Recorder rec)
    {
        var read = await rec.Json(HttpMethod.Get, $"{Payments}/lab/inflight");
        Expect(read, 200, "could not read Payments' in-flight count");
        return read.Number("inflight") ?? throw new StepFailed("Payments' in-flight read had no number");
    }

    /// The `breaker` pipeline's state, as Payments reads it.
    private static async Task<string> BreakerState(Recorder rec)
    {
        var read = await rec.Json(HttpMethod.Get, $"{Payments}/lab/breaker");
        Expect(read, 200, "could not read Payments' breakers");
        return read.Field("breaker");
    }

    private static async Task<int> FraudCount(Recorder rec)
    {
        var read = await rec.Json(HttpMethod.Get, $"{Fraud}/lab/calls");
        Expect(read, 200, "could not read Fraud's count");
        return read.Number("calls") ?? throw new StepFailed("Fraud's count had no number");
    }

    /// What Fraud counted, what Payments holds and its breakers' states, at the end of a step.
    private sealed record Seen(int FraudCalls, int InFlight, string Breaker, string Standard);

    private static async Task<Seen> Look(Recorder rec)
    {
        var calls = await FraudCount(rec);
        var inflight = await InFlight(rec);
        var breakers = await rec.Json(HttpMethod.Get, $"{Payments}/lab/breaker");
        Expect(breakers, 200, "could not read Payments' breakers");
        return new Seen(calls, inflight, breakers.Field("breaker"), breakers.Field("standard"));
    }

    // -- words

    private static string Count(int n, string thing, string? things = null) =>
        $"{n} {(n == 1 ? thing : things ?? thing + "s")}";

    private static string Secs(TimeSpan t) =>
        t < TimeSpan.FromSeconds(1) ? $"{t.TotalMilliseconds:0} ms" : $"{t.TotalSeconds:0.0#} s";

    private static string Took(double ms) => Secs(TimeSpan.FromMilliseconds(ms));

    /// The status and what the body said: the reason of a refusal, the verdict of a payment, or the error.
    private static string Detail(Answer a) =>
        a.Status == 0
            ? "no answer"
            : $"{a.Status} {(a.Field("reason") is { Length: > 0 } r ? r : a.Field("verdict") is { Length: > 0 } v ? v : a.Field("error"))}"
                .TrimEnd();

    private static string Said(Answer a) => $"{Detail(a)} in {Took(a.Ms)}";

    private static string Outcomes(IEnumerable<Answer> answers) =>
        string.Join(", ", answers.GroupBy(Detail).Select(g => $"{g.Count()} × {g.Key}"));

    private static string Range(IReadOnlyList<Answer> answers)
    {
        var (low, high) = (Took(answers.Min(a => a.Ms)), Took(answers.Max(a => a.Ms)));
        return low == high ? $"{low} each" : $"{low} to {high}";
    }

    /// Outcomes with each group's durations: "4 × 201 ok in 506 ms to 513 ms, 3 × 503 bulkhead-full in 6 ms each".
    private static string Grouped(IEnumerable<Answer> answers) =>
        string.Join(", ", answers.GroupBy(Detail).Select(g => $"{g.Count()} × {g.Key} in {Range(g.ToList())}"));

    private static string SeenSaid(Seen seen) =>
        $"Fraud counted {Count(seen.FraudCalls, "call")}; Payments then had {seen.InFlight} in flight.";

    private static void Expect(Answer answer, int status, string why)
    {
        if (answer.Status != status)
            throw new StepFailed($"{why}: {Detail(answer)}, not {status}");
    }

    private static void ExpectOk(Answer answer, string why)
    {
        if (answer.Status is < 200 or > 299)
            throw new StepFailed($"{why}: {Detail(answer)}");
    }
}
