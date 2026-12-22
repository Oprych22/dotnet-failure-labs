using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lab.Scenario;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Tests;

/// The scenario service: its recorder, its waits and its code links. The services are faked (a handler that answers by
/// host): no lab stack is needed.
public class ScenarioTests
{
    /// Stands in for the gateway, Payments, Fraud and Toxiproxy, told apart by host. Payments never reads more than 3
    /// in flight, and a payment sent to the gateway is held until Toxiproxy is reset after it arrived (as the latency
    /// toxic holds it in the lab). Writes down every request it was sent.
    sealed class StuckServices : HttpMessageHandler
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        readonly object _gate = new();
        TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Seen.Enqueue($"{request.Method} {uri.Host} {uri.AbsolutePath}");
            switch (request.Method.Method, uri.Host, uri.AbsolutePath)
            {
                case ("POST", "toxiproxy", "/reset"):
                    lock (_gate)
                    {
                        _release.TrySetResult();
                        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("POST", "gateway", "/payments"):
                    Task held;
                    lock (_gate)
                        held = _release.Task;
                    await held.WaitAsync(ct);
                    return Json(new { id = Guid.NewGuid(), amount = 500, verdict = "ok", fraud_ms = 2.0 }, HttpStatusCode.Created);
                case ("GET", "payments", "/lab/inflight"):
                    return Json(new { inflight = 3 });
                case ("GET", "payments", "/lab/breaker"):
                    return Json(new { breaker = "closed", standard = "closed" });
                case ("GET", "fraud", "/lab/calls"):
                    return Json(new { calls = 0 });
                default:
                    return Json(new { });
            }
        }

        static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }

    /// Answers one call after 50 ms with a 503 and Retry-After, refuses another at the network, and never answers a third.
    sealed class MixedAnswers : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/busy":
                    await Task.Delay(50, ct);
                    var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("{\"error\":\"too busy\",\"reason\":\"capacity\"}", Encoding.UTF8,
                            "application/json"),
                    };
                    busy.Headers.Add("Retry-After", "1");
                    return busy;
                case "/refused":
                    throw new HttpRequestException("Connection refused (toxiproxy:8666)");
                default:
                    await Task.Delay(Timeout.Infinite, ct);
                    throw new InvalidOperationException("not reached");
            }
        }
    }

    [Fact]
    public async Task Recorder_records_ms_and_status_zero()
    {
        var rec = new Recorder(new HttpClient(new MixedAnswers()));
        var headers = new Dictionary<string, string> { ["X-Api-Key"] = "acme", ["Lab-Pipeline"] = "none", ["Other"] = "x" };

        var busy = await rec.Json(HttpMethod.Post, "http://gateway:8080/busy", new { amount = 50 }, headers);
        await Assert.ThrowsAsync<HttpRequestException>(() => rec.Json(HttpMethod.Post, "http://payments:8080/refused"));
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            rec.Json(HttpMethod.Get, "http://fraud:8080/never", timeout: TimeSpan.FromMilliseconds(100)));

        Assert.Equal(503, busy.Status);
        Assert.True(busy.Ms >= 50, $"{busy.Ms}");
        Assert.Equal("1", busy.Headers["Retry-After"]);
        Assert.Equal(3, rec.Calls.Count);

        var first = rec.Calls[0];
        Assert.Equal(("scenario", "gateway", "POST", "/busy", 503), (first.From, first.To, first.Method, first.Path, first.Status));
        var request = JsonSerializer.Serialize(first.Request);
        Assert.Contains("\"X-Api-Key\":\"acme\"", request);
        Assert.Contains("\"Lab-Pipeline\":\"none\"", request);
        Assert.DoesNotContain("Other", request);
        Assert.Contains("\"Retry-After\":\"1\"", JsonSerializer.Serialize(first.Response));
        Assert.True((double)first.Response["ms"]! >= 50);
        // One decimal, as the page shows it.
        Assert.Equal(Math.Round((double)first.Response["ms"]!, 1), (double)first.Response["ms"]!);

        var refused = rec.Calls[1];
        Assert.Equal(("payments", 0), (refused.To, refused.Status));
        Assert.Contains("Connection refused", JsonSerializer.Serialize(refused.Response));
        Assert.True(refused.Response.ContainsKey("ms"));

        var gaveUp = rec.Calls[2];
        Assert.Equal(("fraud", 0), (gaveUp.To, gaveUp.Status));
        Assert.Contains("the client gave up", JsonSerializer.Serialize(gaveUp.Response));
        Assert.True((double)gaveUp.Response["ms"]! >= 100);
    }

    [Fact]
    public async Task Until_gives_up_with_what_it_waited_for()
    {
        // In the lab OpenTelemetry listens to the step's activity; here this does, so the step has a trace id.
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "scenario",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var services = new StuckServices();
        var steps = new Steps(new HttpClient(services), NullLogger<Steps>.Instance,
            new StepOptions(Deadline: TimeSpan.FromSeconds(1)));

        var started = DateTime.UtcNow;
        var result = await steps.Run("no-timeout");

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Contains("did not see", result.Said);
        Assert.Contains("10 payments in flight", result.Said); // what it waited for
        Assert.Contains("3 in flight", result.Said);           // what it last saw
        Assert.Matches(new Regex("^[0-9a-f]{32}$"), result.TraceId);
        // The calls are kept: the ten held payments (answered once Toxiproxy was reset) and the last read.
        Assert.Equal(10, result.Calls.Count(c => (c.To, c.Method, c.Path) == ("gateway", "POST", "/payments")));
        Assert.Single(result.Calls, c => c.Path == "/lab/inflight");
        // The toxic was removed after the step gave up, and the page sees that call too.
        var seen = services.Seen.ToList();
        var toxic = seen.LastIndexOf("POST toxiproxy /proxies/fraud/toxics");
        Assert.True(toxic >= 0);
        Assert.Contains("POST toxiproxy /reset", seen[(toxic + 1)..]);
        Assert.Contains(result.Calls, c => (c.To, c.Method, c.Path, c.Status) == ("toxiproxy", "POST", "/reset", 204));
    }

    /// Every payment is refused 503 `unreachable`, Fraud counts no call, and Fraud's faults cannot be cleared.
    sealed class FraudDown : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            return Task.FromResult((request.Method.Method, uri.Host, uri.AbsolutePath) switch
            {
                ("POST", "gateway", "/payments") => Json(new { error = "fraud check failed", reason = "unreachable" },
                    HttpStatusCode.ServiceUnavailable),
                ("DELETE", "fraud", "/lab/faults") => Json(new { error = "broken" }, HttpStatusCode.InternalServerError),
                ("GET", "fraud", "/lab/calls") => Json(new { calls = 0 }),
                ("GET", "payments", "/lab/inflight") => Json(new { inflight = 0 }),
                ("GET", "payments", "/lab/breaker") => Json(new { breaker = "closed", standard = "closed" }),
                _ => Json(new { }),
            });
        }

        static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task Said_follows_what_came_back()
    {
        var steps = new Steps(new HttpClient(new FraudDown()), NullLogger<Steps>.Instance);

        var retry = await steps.Run("retry");
        var healthy = await steps.Run("healthy");

        Assert.Contains("503 unreachable", retry.Said);
        Assert.Contains("No call reached Fraud", retry.Said);
        Assert.DoesNotContain("-1", retry.Said);
        Assert.Contains("The clean-up failed: could not clear the faults on Fraud (500", retry.Said);
        Assert.Contains("did not get a verdict from Fraud", healthy.Said);
        Assert.DoesNotContain("went through", healthy.Said);
    }

    /// overload, found from the test's own folder.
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
