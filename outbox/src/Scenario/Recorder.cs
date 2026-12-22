using System.Net.Http.Json;
using System.Text.Json;

namespace Lab.Scenario;

/// One call the scenario made, as the page shows it. Jwt is always null in this lab: no call carries a token.
public sealed record Call(string From, string To, string Method, string Path, int Status,
    Dictionary<string, object?> Request, Dictionary<string, object?> Response, JsonElement? Jwt);

/// What came back: the status, the body if it was JSON (else Text), and the headers the page shows.
public sealed record Answer(int Status, JsonElement? Json, string Text, IReadOnlyDictionary<string, string> Headers)
{
    public string Field(string name) =>
        Json is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()
            : "";

    /// The body as a list (a JSON array), or empty.
    public IReadOnlyList<JsonElement> Rows =>
        Json is { ValueKind: JsonValueKind.Array } j ? j.EnumerateArray().ToList() : [];
}

/// Sends the scenario's calls and writes each one down, in order. `To` is the service's host name (api, relay, sender,
/// bank), or `sqs` for a call to ElasticMQ. Nothing secret passes through here: the scenario holds no password.
public sealed class Recorder(HttpClient http)
{
    private const string Scenario = "scenario";
    private static readonly string[] RequestHeadersShown = ["Idempotency-Key"];
    private static readonly string[] ResponseHeadersShown = ["Idempotent-Replayed", "Location"];

    /// Lock it to change it: in racing-retries one call is still in flight while others are written down.
    public List<Call> Calls { get; } = [];

    private void Add(Call call)
    {
        lock (Calls)
            Calls.Add(call);
    }

    /// An HTTP call with an optional JSON body and headers. `timeout` is the client's patience: when it runs out the
    /// call is written down with status 0 and the error, and the TaskCanceledException goes to the caller.
    public async Task<Answer> Json(HttpMethod method, string url, object? body = null,
        IReadOnlyDictionary<string, string>? headers = null, TimeSpan? timeout = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body != null)
            request.Content = JsonContent.Create(body);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.Add(name, value);

        var uri = request.RequestUri!;
        var shownRequest = new Dictionary<string, object?>();
        var shownHeaders = RequestHeadersShown.Where(n => headers?.ContainsKey(n) == true)
            .ToDictionary(n => n, n => headers![n]);
        if (shownHeaders.Count > 0)
            shownRequest["headers"] = shownHeaders;
        if (body != null)
            shownRequest["body"] = JsonSerializer.SerializeToElement(body);

        using var patience = new CancellationTokenSource(timeout ?? Timeout.InfiniteTimeSpan);
        HttpResponseMessage sent;
        try
        {
            sent = await http.SendAsync(request, patience.Token);
        }
        catch (Exception e)
        {
            // No answer at all: the page still shows the call, with status 0 and why.
            var why = e is TaskCanceledException && patience.IsCancellationRequested
                ? $"no answer within {timeout!.Value.TotalSeconds:0.#} s (the client gave up)"
                : e.Message;
            Add(new Call(Scenario, uri.Host, method.Method, uri.PathAndQuery, 0, shownRequest,
                new Dictionary<string, object?> { ["error"] = why }, null));
            throw;
        }
        using var response = sent;
        var text = await response.Content.ReadAsStringAsync();
        JsonElement? json = null;
        try
        {
            if (text.Length > 0)
                json = JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException)
        {
        }

        var seen = new Dictionary<string, string>();
        foreach (var name in ResponseHeadersShown)
            if (response.Headers.TryGetValues(name, out var values))
                seen[name] = string.Join(", ", values);
        var shownResponse = new Dictionary<string, object?>();
        if (seen.Count > 0)
            shownResponse["headers"] = seen;
        shownResponse["body"] = json is { } j ? j : text.Length > 2000 ? text[..2000] + "..." : text;

        var answer = new Answer((int)response.StatusCode, json, text, seen);
        Add(new Call(Scenario, uri.Host, method.Method, uri.PathAndQuery, answer.Status, shownRequest,
            shownResponse, null));
        return answer;
    }

    /// A call to ElasticMQ through the AWS SDK, written down as `POST /<queue> <action>` to `sqs`: status 200 when it
    /// worked, 0 (and the error) when it did not. `shown` picks what the page shows of the result.
    public async Task<T> Sqs<T>(string action, string queue, object shownRequest, Func<Task<T>> call,
        Func<T, object> shown)
    {
        var request = new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(shownRequest) };
        var path = $"/{queue} {action}";
        T result;
        try
        {
            result = await call();
        }
        catch (Exception e)
        {
            Add(new Call(Scenario, "sqs", "POST", path, 0, request,
                new Dictionary<string, object?> { ["error"] = e.Message }, null));
            throw;
        }
        Add(new Call(Scenario, "sqs", "POST", path, 200, request,
            new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(shown(result)) }, null));
        return result;
    }
}
