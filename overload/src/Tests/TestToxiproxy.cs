using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Lab.Tests;

/// The Toxiproxy API as the tests use it. Proxies listen on a port Toxiproxy picks and point at runner:<port>, an
/// Upstream hosted in the test process; the URL returned is the one the runner uses to reach the proxy.
public static class TestToxiproxy
{
    public static readonly string Api = Environment.GetEnvironmentVariable("TEST_TOXIPROXY") ?? "http://toxi:8474";
    static readonly HttpClient Http = new();

    public static async Task<string> Proxy(string name, int upstreamPort)
    {
        await Http.DeleteAsync($"{Api}/proxies/{name}");
        var body = new JsonObject { ["name"] = name, ["listen"] = "0.0.0.0:0", ["upstream"] = $"runner:{upstreamPort}", ["enabled"] = true };
        var response = await Http.PostAsJsonAsync($"{Api}/proxies", body);
        response.EnsureSuccessStatusCode();
        var listen = (await response.Content.ReadFromJsonAsync<JsonObject>())!["listen"]!.GetValue<string>();
        return $"http://toxi:{listen[(listen.LastIndexOf(':') + 1)..]}";
    }

    /// A downstream latency toxic: the answer is held for ms.
    public static async Task Latency(string name, int ms)
    {
        await Http.DeleteAsync($"{Api}/proxies/{name}/toxics/latency"); // a second call replaces the first
        var body = new JsonObject
        {
            ["name"] = "latency", ["type"] = "latency", ["stream"] = "downstream",
            ["attributes"] = new JsonObject { ["latency"] = ms },
        };
        (await Http.PostAsJsonAsync($"{Api}/proxies/{name}/toxics", body)).EnsureSuccessStatusCode();
    }

    public static async Task Disable(string name) =>
        (await Http.PostAsJsonAsync($"{Api}/proxies/{name}", new JsonObject { ["enabled"] = false })).EnsureSuccessStatusCode();

    /// Enables every proxy and removes every toxic.
    public static async Task Reset() => (await Http.PostAsync($"{Api}/reset", null)).EnsureSuccessStatusCode();
}
