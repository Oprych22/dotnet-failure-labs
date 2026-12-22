using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lab.Common;
using Lab.Scenario;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Tests;

/// The scenario service: its recorder, its waits and its code links. The services are faked (a handler that answers by
/// host); the queues are real (ElasticMQ from test.sh), as the scenario purges and reads them with the SDK.
public class ScenarioTests
{
    /// Stands in for api, relay, sender and bank, told apart by host. The bank never has a transfer and the sender
    /// never a delivery, so any wait for one runs to its deadline. Writes down every request it was sent.
    sealed class StuckServices : HttpMessageHandler
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        /// A host whose POST /lab/faults fails at the network (the call never gets an answer).
        public string? FaultsUnreachableOn { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Seen.Enqueue($"{request.Method} {uri.Host} {uri.AbsolutePath}");
            if ((request.Method.Method, uri.Host, uri.AbsolutePath) == ("POST", FaultsUnreachableOn, "/lab/faults"))
                throw new HttpRequestException($"Connection reset ({uri.Host})");
            var id = Guid.NewGuid();
            return Task.FromResult((request.Method.Method, uri.Host, uri.AbsolutePath) switch
            {
                ("POST", "api", "/payments") => Json(new { id, status = "accepted", amount = 75, currency = "GBP", payee = "x" },
                    HttpStatusCode.Created),
                ("GET", "api", var p) when p.StartsWith("/payments/") => Json(new { id, status = "accepted" }),
                ("GET", "api", "/lab/outbox") => Json(new[] { new { id = 1, created_at = DateTime.UtcNow, published_at = (DateTime?)null } }),
                ("GET", _, "/lab/payments" or "/lab/deliveries" or "/transfers") => Json(Array.Empty<object>()),
                _ => Json(new { }),
            });
        }

        static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }

    static string Name(string url) => url[(url.LastIndexOf('/') + 1)..];

    [Fact]
    public async Task Recorder_records_an_sqs_call()
    {
        var rec = new Recorder(new HttpClient());

        var depth = await rec.Sqs("GetQueueAttributes", "payments", new { attributes = "ApproximateNumberOfMessages" },
            () => Task.FromResult(3), n => new { visible = n });
        await Assert.ThrowsAsync<HttpRequestException>(() => rec.Sqs<int>("PurgeQueue", "payments-dlq", new { },
            () => throw new HttpRequestException("Connection refused (elasticmq:1)"), n => n));

        Assert.Equal(3, depth);
        Assert.Equal(2, rec.Calls.Count);
        var ok = rec.Calls[0];
        Assert.Equal(("scenario", "sqs", "POST", "/payments GetQueueAttributes", 200),
            (ok.From, ok.To, ok.Method, ok.Path, ok.Status));
        Assert.Null(ok.Jwt);
        Assert.Contains("ApproximateNumberOfMessages", JsonSerializer.Serialize(ok.Request));
        Assert.Contains("\"visible\":3", JsonSerializer.Serialize(ok.Response));
        var failed = rec.Calls[1];
        Assert.Equal(("sqs", "/payments-dlq PurgeQueue", 0), (failed.To, failed.Path, failed.Status));
        Assert.Contains("Connection refused", JsonSerializer.Serialize(failed.Response));
    }

    [Fact]
    public async Task Until_gives_up_with_what_it_waited_for()
    {
        // In the lab OpenTelemetry listens to the step's activity; here this does, so the step has a trace id.
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "scenario", // Steps.Source; not named through it (its type initialiser would call back here)
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var (main, dlq) = await TestQueues.New("scenario");
        var services = new StuckServices();
        var steps = new Steps(new HttpClient(services), Sqs.Client(TestQueues.Url), NullLogger<Steps>.Instance,
            new StepOptions(Name(main), Name(dlq), Deadline: TimeSpan.FromSeconds(1)));

        var started = DateTime.UtcNow;
        var result = await steps.Run("queue-down");

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Contains("did not see", result.Said);
        Assert.Contains("paid", result.Said); // what it was waiting for: the sender's paid delivery
        Assert.Matches(new Regex("^[0-9a-f]{32}$"), result.TraceId);
        Assert.Contains(result.Calls, c => (c.To, c.Method, c.Path) == ("api", "POST", "/payments"));
        // The fault it set on the relay was cleared after the step gave up, and the page sees that call too.
        var seen = services.Seen.ToList();
        var set = seen.LastIndexOf("POST relay /lab/faults");
        Assert.True(set >= 0);
        Assert.Contains("DELETE relay /lab/faults", seen[(set + 1)..]);
        Assert.Equal(("relay", "DELETE", "/lab/faults", 200),
            result.Calls.Where(c => c.To == "relay").Select(c => (c.To, c.Method, c.Path, c.Status)).Last());
    }

    [Fact]
    public async Task A_fault_that_could_not_be_set_is_still_cleared()
    {
        var (main, dlq) = await TestQueues.New("scenario");
        var services = new StuckServices { FaultsUnreachableOn = "relay" };
        var steps = new Steps(new HttpClient(services), Sqs.Client(TestQueues.Url), NullLogger<Steps>.Instance,
            new StepOptions(Name(main), Name(dlq), Deadline: TimeSpan.FromSeconds(1)));

        var result = await steps.Run("queue-down");

        Assert.StartsWith("The step stopped", result.Said);
        var seen = services.Seen.ToList();
        var set = seen.LastIndexOf("POST relay /lab/faults");
        Assert.True(set >= 0);
        Assert.Contains("DELETE relay /lab/faults", seen[(set + 1)..]);
    }

    /// outbox, found from the test's own folder.
    static string LabDir()
    {
        var src = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(src, "Lab.sln")))
            src = Path.GetDirectoryName(src) ?? throw new InvalidOperationException("Lab.sln not found");
        return Path.GetDirectoryName(src)!;
    }

    [Fact]
    public void Links_stay_inside_their_files()
    {
        var lab = LabDir();
        foreach (var id in Steps.Ids)
        {
            var links = Links.For(id);
            Assert.NotEmpty(links);
            foreach (var link in links)
            {
                var m = Regex.Match(link, @"^(src/[A-Za-z/]+\.cs)#L(\d+)-L(\d+)$");
                Assert.True(m.Success, $"{id}: {link}");
                var lines = File.ReadAllLines(Path.Combine(lab, m.Groups[1].Value)).Length;
                int first = int.Parse(m.Groups[2].Value), last = int.Parse(m.Groups[3].Value);
                Assert.True(first >= 1 && first <= last && last <= lines, $"{id}: {link} (file has {lines} lines)");
            }
        }
    }

    /// The page's `:::step` blocks, in order, are the scenario's steps. test.sh mounts page.md beside src/.
    [Fact]
    public void Ids_match_the_page()
    {
        var page = Path.Combine(LabDir(), "page.md");
        Assert.True(File.Exists(page), $"{page} not found (test.sh mounts it)");
        var ids = File.ReadAllLines(page)
            .Where(l => l.StartsWith(":::step "))
            .Select(l => l[":::step ".Length..].Trim())
            .ToList();
        Assert.Equal(Steps.Ids, ids);
    }
}
