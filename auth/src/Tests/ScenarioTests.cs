using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lab.Scenario;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yarp.ReverseProxy.Forwarder;

namespace Lab.Tests;

/// The scenario's contract with the knowledge site: POST /steps/<id> -> {said, calls, trace_id, code},
/// GET /last-step -> {at}. Keycloak is faked; nothing here needs the lab running.
public class ScenarioTests
{
    private sealed class FakeTokenEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonSerializer.Serialize(new
            {
                access_token = TestTokens.Make("payments-api", groups: ["approver"]),
                refresh_token = "r",
                expires_in = 300,
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static WebApplicationFactory<Entry> App(Action<IServiceCollection>? more = null) =>
        new WebApplicationFactory<Entry>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<Secrets>();
            s.AddSingleton(new Secrets(
                new Dictionary<string, string> { ["sam"] = "pw-sam", ["priya"] = "pw-priya", ["ana"] = "pw-ana" },
                "admin-secret", "svc-secret", "pg-secret", "bff-secret"));
            s.AddHttpClient("lab").ConfigurePrimaryHttpMessageHandler(() => new FakeTokenEndpoint());
            more?.Invoke(s);
        }));

    [Fact]
    public async Task A_step_answers_the_contract_and_shows_no_password()
    {
        await using var app = App();
        var http = app.CreateClient();

        var before = await http.GetFromJsonAsync<JsonElement>("/last-step");
        Assert.Equal(JsonValueKind.Null, before.GetProperty("at").ValueKind);

        var response = await http.PostAsync("/steps/sign-in", null);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var step = JsonDocument.Parse(text).RootElement;

        Assert.Contains("signed in", step.GetProperty("said").GetString());
        Assert.Matches(new Regex("^[0-9a-f]{32}$"), step.GetProperty("trace_id").GetString());
        Assert.NotEqual(0, step.GetProperty("code").GetArrayLength());
        var calls = step.GetProperty("calls");
        Assert.Equal(2, calls.GetArrayLength());
        var first = calls[0];
        foreach (var key in new[] { "from", "to", "method", "path", "status", "request", "response", "jwt" })
            Assert.True(first.TryGetProperty(key, out _), key);
        Assert.Equal("keycloak", first.GetProperty("to").GetString());
        Assert.Equal("(hidden)", first.GetProperty("request").GetProperty("body").GetProperty("password").GetString());
        Assert.DoesNotContain("pw-", text);

        var after = await http.GetFromJsonAsync<JsonElement>("/last-step");
        Assert.True(after.GetProperty("at").TryGetDateTimeOffset(out _));
    }

    [Fact]
    public async Task An_unknown_step_is_404()
    {
        await using var app = App();
        var response = await app.CreateClient().PostAsync("/steps/no-such-step", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// auth, found from the test's own folder.
    private static string LabDir()
    {
        var src = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(src, "Lab.sln")))
            src = Path.GetDirectoryName(src) ?? throw new InvalidOperationException("Lab.sln not found");
        return Path.GetDirectoryName(src)!;
    }

    [Fact]
    public void Every_step_id_is_on_the_page_in_order()
    {
        Assert.Equal(
        [
            "sign-in", "junk-at-the-door", "sam-creates", "sam-approves-own", "priya-over-limit", "ana-other-company",
            "priya-approves", "ledger-direct", "remove-priya",
            "bff-sign-in", "bff-refresh", "refresh-reuse", "bff-approves", "bff-sign-out",
            "reset",
        ], Steps.Ids); // page.md's :::step blocks come in this order (the tests cannot see page.md: only src/ is mounted)
    }

    [Fact]
    public void Every_step_has_code_links_that_are_inside_their_files()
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

    /// What the scenario's browser and thief reach: the BFF (in memory, its back channel to Keycloak and its gateway
    /// faked) and Keycloak's login pages. Keeps cookies in the jar, as the real HttpClientHandler does.
    private sealed class FakeWorld(HttpMessageInvoker bff, FakeKeycloak keycloak, CookieContainer jar) : HttpMessageHandler
    {
        private string? _state; // the state of the last sign-in Keycloak was asked for

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (jar.GetCookieHeader(uri) is { Length: > 0 } cookies)
                request.Headers.Add("Cookie", cookies);
            HttpResponseMessage response;
            if (uri.Host == "bff")
                response = await bff.SendAsync(request, ct);
            else if (uri.AbsolutePath.EndsWith("/openid-connect/auth"))
            {
                var q = QueryHelpers.ParseQuery(uri.Query);
                _state = q["state"];
                keycloak.IdNonce = q["nonce"];
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(File.ReadAllText("keycloak-login.html"), Encoding.UTF8, "text/html"),
                };
            }
            else if (uri.AbsolutePath.Contains("/login-actions/authenticate"))
                response = new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri($"http://bff:8080/callback?state={_state}&code=the-code") },
                };
            else
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var c in set)
                    jar.SetCookies(uri, c);
            return response;
        }
    }

    /// The scenario with its browser and thief wired to an in-memory BFF.
    private sealed class World(IAsyncDisposable bff, IAsyncDisposable app, HttpClient http, FakeKeycloak keycloak) : IAsyncDisposable
    {
        public FakeKeycloak Keycloak { get; } = keycloak;
        public HttpClient Http { get; } = http;
        public async ValueTask DisposeAsync() { await app.DisposeAsync(); await bff.DisposeAsync(); }
    }

    private static World StartWorld()
    {
        var keycloak = new FakeKeycloak();
        var gateway = new FakeGateway
        {
            Body = """{"approverPerToken":true,"claims":{"sub":"priya-sub","azp":"payments-bff","groups":["approver"]}}""",
        };
        var bff = new LabFactory<Lab.Bff.Entry>(s =>
        {
            s.AddSingleton<Lab.Bff.ISessionStore>(new Lab.Bff.MemorySessionStore());
            s.AddSingleton(new Lab.Bff.Keycloak(
                new HttpClient(keycloak) { BaseAddress = new Uri("http://keycloak:8080") }, "bff-test-secret"));
            s.AddSingleton<IForwarderHttpClientFactory>(gateway);
        });
        var toBff = bff.Server.CreateHandler();
        var app = App(s =>
        {
            foreach (var who in new[] { "browser", "thief" })
                s.AddHttpClient(who).ConfigurePrimaryHttpMessageHandler(sp => new FakeWorld(
                    new HttpMessageInvoker(toBff, disposeHandler: false), keycloak,
                    sp.GetRequiredKeyedService<CookieContainer>(who)));
        });
        var http = app.CreateClient();
        return new World(bff, app, http, keycloak);
    }

    [Fact]
    public async Task Refresh_reuse_after_sign_out_starts_a_fresh_session()
    {
        await using var world = StartWorld();
        world.Keycloak.Rotate = true;
        string said = "";
        foreach (var id in new[] { "bff-sign-in", "bff-refresh", "bff-sign-out", "refresh-reuse" })
        {
            var step = await (await world.Http.PostAsync($"/steps/{id}", null)).Content.ReadFromJsonAsync<JsonElement>();
            said = step.GetProperty("said").GetString()!;
            Assert.DoesNotContain("The step stopped", said);
        }
        // The used token from before the sign-out is dead: reuse must start over, not replay it.
        Assert.StartsWith("(bff-refresh ran first", said);
        Assert.Contains("/api/whoami answered 200", said);
    }

    [Fact]
    public async Task Bff_sign_in_shows_the_pre_login_cookie_and_the_session_cookie_apart()
    {
        await using var world = StartWorld();
        var step = await (await world.Http.PostAsync("/steps/bff-sign-in", null)).Content.ReadFromJsonAsync<JsonElement>();
        var said = step.GetProperty("said").GetString()!;
        Assert.Contains("Set-Cookie lab-login (max-age=300; path=/callback; samesite=lax; httponly)", said);
        Assert.Contains("sent back with the state on the callback", said);
        Assert.Contains("Set-Cookie lab-session with path=/; samesite=strict; httponly.", said);

        var calls = step.GetProperty("calls").EnumerateArray().ToList();
        var callback = calls.Single(c => c.GetProperty("path").GetString()!.StartsWith("/callback"));
        Assert.Contains("lab-login=", callback.GetProperty("request").GetProperty("headers").GetProperty("Cookie").GetString());
    }

    [Fact]
    public async Task No_browser_call_returns_a_token()
    {
        await using var world = StartWorld();
        var http = world.Http;

        var calls = new List<JsonElement>();
        foreach (var id in new[] { "bff-sign-in", "bff-refresh" })
        {
            var step = await (await http.PostAsync($"/steps/{id}", null)).Content.ReadFromJsonAsync<JsonElement>();
            Assert.DoesNotContain("The step stopped", step.GetProperty("said").GetString());
            calls.AddRange(step.GetProperty("calls").EnumerateArray());
        }

        var jwt = new Regex(@"eyJ[\w-]+\.[\w-]+\.[\w-]*");
        var browser = calls.Where(c => c.GetProperty("from").GetString() == "browser").ToList();
        Assert.True(browser.Count >= 6, $"{browser.Count} browser calls");
        foreach (var call in browser)
        {
            var response = call.GetProperty("response").GetRawText();
            Assert.DoesNotMatch(jwt, response);
            Assert.DoesNotContain(FakeKeycloak.Access, response);
            Assert.DoesNotContain(FakeKeycloak.Refresh, response);
            Assert.Equal(JsonValueKind.Null, call.GetProperty("jwt").ValueKind);
        }
        // The check can see a token where there is one: the thief's copy of the BFF's store has them.
        Assert.Contains(calls, c => c.GetProperty("from").GetString() == "thief"
                                    && jwt.IsMatch(c.GetProperty("response").GetRawText())
                                    && c.GetProperty("response").GetRawText().Contains(FakeKeycloak.Refresh));
    }

    [Fact]
    public void Forget_empties_a_cookie_jar()
    {
        var jar = new CookieContainer();
        jar.Add(new Uri("http://bff:8080"), new Cookie("lab-session", "abc"));
        jar.Add(new Uri("http://localhost:8117"), new Cookie("KC_RESTART", "x", "/realms/lab/"));

        Steps.Forget(jar);

        Assert.Equal("", jar.GetCookieHeader(new Uri("http://bff:8080/api/whoami")));
        Assert.Equal("", jar.GetCookieHeader(new Uri("http://localhost:8117/realms/lab/protocol")));
    }
}
