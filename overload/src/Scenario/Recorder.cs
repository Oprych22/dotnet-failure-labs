using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace Lab.Scenario;

/// One call the scenario made, as the page shows it. Jwt is always null in this lab: no call carries a token.
public sealed record Call(string From, string To, string Method, string Path, int Status,
    Dictionary<string, object?> Request, Dictionary<string, object?> Response, JsonElement? Jwt);

/// What came back: the status, the body if it was JSON (else Text), the headers the page shows, and how long the call
/// took as the client measured it (ms).
public sealed record Answer(int Status, JsonElement? Json, string Text, IReadOnlyDictionary<string, string> Headers,
    double Ms)
{
    public string Field(string name) =>
        Json is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()
            : "";

    /// A whole-number field of the body, or null.
    public int? Number(string name) => int.TryParse(Field(name), out var n) ? n : null;
}

/// Sends the scenario's calls and writes each one down, in the order the answers came. `To` is the service's host
/// name (gateway, payments, fraud, toxiproxy). Every call's response part carries `ms`, its duration as the client
/// measured it, also when no answer came.
public sealed class Recorder(HttpClient http)
{
    private const string Scenario = "scenario";
    private static readonly string[] RequestHeadersShown = ["X-Api-Key", "Lab-Pipeline"];
    private static readonly string[] ResponseHeadersShown = ["Retry-After"];

    /// Lock it to read or change it: in a burst, answers are written down as they come, from many tasks at once.
    public List<Call> Calls { get; } = [];

    private void Add(Call call)
    {
        lock (Calls)
            Calls.Add(call);
    }

    /// A recorder for the same client whose calls are not (yet) this one's: a wait polls through it and keeps only
    /// the last read (`Keep`), so calls of a burst still in flight are never lost.
    public Recorder Scratch() => new(http);

    public void Keep(Recorder scratch)
    {
        lock (scratch.Calls)
            foreach (var call in scratch.Calls)
                Add(call);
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
        var clock = Stopwatch.StartNew();
        HttpResponseMessage sent;
        string text;
        try
        {
            sent = await http.SendAsync(request, patience.Token);
            text = await sent.Content.ReadAsStringAsync(patience.Token);
        }
        catch (Exception e)
        {
            // No answer at all: the page still shows the call, with status 0, why, and how long it waited.
            var why = e is TaskCanceledException && patience.IsCancellationRequested
                ? $"no answer within {timeout!.Value.TotalSeconds:0.#} s (the client gave up)"
                : e.Message;
            Add(new Call(Scenario, uri.Host, method.Method, uri.PathAndQuery, 0, shownRequest,
                new Dictionary<string, object?> { ["error"] = why, ["ms"] = Ms(clock) }, null));
            throw;
        }
        var ms = Ms(clock);
        using var response = sent;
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
        shownResponse["ms"] = ms;

        var answer = new Answer((int)response.StatusCode, json, text, seen, ms);
        Add(new Call(Scenario, uri.Host, method.Method, uri.PathAndQuery, answer.Status, shownRequest,
            shownResponse, null));
        return answer;
    }

    private static double Ms(Stopwatch clock) => Math.Round(clock.Elapsed.TotalMilliseconds, 1);
}
