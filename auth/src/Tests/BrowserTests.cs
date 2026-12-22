using System.Net;
using Lab.Scenario;

namespace Lab.Tests;

/// The scenario's Browser: reads Keycloak's login form, follows redirects one hop at a time, and the thief is a
/// second browser with its own cookie jar.
public class BrowserTests
{
    private sealed class Routes(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request));
        }
    }

    [Fact]
    public void LoginForm_reads_action_and_hidden_fields()
    {
        var html = File.ReadAllText("keycloak-login.html");

        var (action, fields) = Browser.LoginForm(html);

        // The action is on Keycloak's front host, and &amp; in the page is & in the URL.
        Assert.StartsWith("http://localhost:8117/realms/lab/login-actions/authenticate?session_code=", action);
        Assert.Contains("&execution=", action);
        Assert.DoesNotContain("&amp;", action);
        Assert.Equal("", fields["credentialId"]);
        Assert.DoesNotContain("username", fields.Keys); // the caller supplies username and password
    }

    [Fact]
    public async Task Follow_resolves_relative_locations()
    {
        var routes = new Routes(r => r.RequestUri!.AbsolutePath == "/start"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("/next?x=1", UriKind.Relative) } }
            : new HttpResponseMessage(HttpStatusCode.OK));
        var http = new HttpClient(routes);
        var browser = new Browser(new Recorder(http), http, new CookieContainer());

        var first = await browser.Get("http://localhost:8117/start");
        var second = await browser.Follow(first);

        Assert.Equal(200, second.Status);
        Assert.Equal("http://localhost:8117/next?x=1", routes.Urls[1]);
    }

    [Fact]
    public async Task Api_sends_the_csrf_header_unless_asked_not_to()
    {
        var seen = new List<string?>();
        var http = new HttpClient(new Routes(r =>
        {
            seen.Add(r.Headers.TryGetValues("X-CSRF", out var v) ? v.Single() : null);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var browser = new Browser(new Recorder(http), http, new CookieContainer());

        await browser.Api(HttpMethod.Get, "/payments");
        await browser.Api(HttpMethod.Get, "/payments", csrf: false);

        Assert.Equal(["1", null], seen);
    }

    [Fact]
    public async Task Thief_has_its_own_jar_and_from_thief()
    {
        var bff = new Uri("http://bff:8080");
        var victimJar = new CookieContainer();
        victimJar.Add(bff, new Cookie("lab-session", "abc123"));
        var thiefJar = new CookieContainer();
        var http = new HttpClient(new Routes(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var rec = new Recorder(http);
        var victim = new Browser(rec, http, victimJar);
        var thief = new Browser(rec, http, thiefJar, from: "thief");

        Assert.Empty(thiefJar.GetCookies(bff));
        thief.StealCookie(victim);
        await thief.Api(HttpMethod.Get, "/payments");

        Assert.Equal("abc123", thiefJar.GetCookies(bff)["lab-session"]!.Value);
        Assert.Equal("thief", rec.Calls[0].From);
        Assert.Contains("lab-session=abc123", System.Text.Json.JsonSerializer.Serialize(rec.Calls[0].Request));
    }

    [Fact]
    public async Task Follow_before_any_call_fails_plainly()
    {
        var http = new HttpClient(new Routes(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var browser = new Browser(new Recorder(http), http, new CookieContainer());
        await Assert.ThrowsAsync<StepFailed>(() => browser.Follow(new Answer(302, null, "/x")));
    }
}
