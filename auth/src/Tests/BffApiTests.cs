using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;
using Lab.Bff;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Forwarder;

namespace Lab.Tests;

/// Stands in for the gateway: answers with the Authorization header it got (or with Body, when set), and records
/// each call.
public sealed class FakeGateway : IForwarderHttpClientFactory
{
    public string? Body { get; set; }
    public ConcurrentQueue<(string Host, string Path, string? Authorization, string? Cookie)> Calls { get; } = new();

    public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => new(new Handler(this));

    private sealed class Handler(FakeGateway owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var auth = request.Headers.Authorization?.ToString();
            var cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : null;
            owner.Calls.Enqueue((request.RequestUri!.Host, request.RequestUri.AbsolutePath, auth, cookie));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(owner.Body ?? auth ?? "") });
        }
    }
}

public class BffApiTests
{
    private sealed class Setup : IAsyncDisposable
    {
        public FakeKeycloak Keycloak { get; } = new() { IdNonce = "n" };
        public FakeGateway Gateway { get; } = new();
        public MemorySessionStore Store { get; } = new();
        public LabFactory<Lab.Bff.Entry> App { get; }
        public HttpClient Client { get; }

        public Setup()
        {
            App = new LabFactory<Lab.Bff.Entry>(s =>
            {
                s.AddSingleton<ISessionStore>(Store);
                s.AddSingleton(new Lab.Bff.Keycloak(
                    new HttpClient(Keycloak) { BaseAddress = new Uri("http://keycloak:8080") }, "bff-test-secret"));
                s.AddSingleton<IForwarderHttpClientFactory>(Gateway);
            });
            Client = App.CreateClient(new() { AllowAutoRedirect = false });
        }

        /// A signed-in session whose access token has `accessLife` left.
        public Task<string> SignedIn(TimeSpan accessLife)
        {
            var now = DateTimeOffset.UtcNow;
            return Store.Create(new Tokens("old-access", "old-refresh", "old-id", now + accessLife, now.AddMinutes(30)));
        }

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? session, bool csrf = true)
        {
            var request = new HttpRequestMessage(method, path);
            if (session != null)
                request.Headers.Add("Cookie", $"{SignIn.CookieName}={session}");
            if (csrf)
                request.Headers.Add("X-CSRF", "1");
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> WhoAmI(string? session, bool csrf = true) =>
            Send(HttpMethod.Get, "/api/whoami", session, csrf);

        /// Waits until a token call is under way, or fails the test after 5 s.
        public async Task RefreshInFlight()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Keycloak.TokenForms.Count == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the refresh never started");
                await Task.Delay(10);
            }
        }

        public int Refreshes => Keycloak.TokenForms.Count(f => f.Contains("grant_type=refresh_token"));

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    [Fact]
    public async Task Api_without_cookie_is_401()
    {
        await using var t = new Setup();
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.WhoAmI(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.WhoAmI("never-issued")).StatusCode);
        Assert.Empty(t.Gateway.Calls);
    }

    [Fact]
    public async Task Api_without_csrf_header_is_403()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromMinutes(5));
        var response = await t.WhoAmI(id, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("X-CSRF header required", body.GetProperty("error").GetString());
        Assert.Empty(t.Gateway.Calls);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("X-CSRF"));
    }

    [Fact]
    public async Task Api_swaps_the_cookie_for_the_bearer_token()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromMinutes(5));
        var response = await t.WhoAmI(id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(t.Gateway.Calls);
        Assert.Equal(("gateway", "/whoami", "Bearer old-access", (string?)null), call);
        Assert.Equal(0, t.Refreshes);
    }

    [Fact]
    public async Task Near_expiry_refreshes_once_and_stores_the_rotated_token()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromSeconds(10));
        var response = await t.WhoAmI(id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"Bearer {FakeKeycloak.Access}", await response.Content.ReadAsStringAsync());

        var form = HttpUtility.ParseQueryString(Assert.Single(t.Keycloak.TokenForms));
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("old-refresh", form["refresh_token"]);

        var session = (await t.Store.Find(id))!;
        Assert.Equal(FakeKeycloak.Refresh, session.Tokens.Refresh);
        Assert.Equal(session.Tokens.RefreshExpires, session.ExpiresAt);
        Assert.Contains(t.App.Logs.Lines, l => l == $"Refreshed tokens for session {id[..6]}: new refresh token");

        // The new access token has five minutes: the next call does not refresh again.
        await t.WhoAmI(id);
        Assert.Equal(1, t.Refreshes);
    }

    [Fact]
    public async Task A_refresh_answer_without_an_ID_token_keeps_the_one_stored()
    {
        await using var t = new Setup();
        t.Keycloak.RefreshWithoutId = true;
        var id = await t.SignedIn(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await t.WhoAmI(id)).StatusCode);
        var session = (await t.Store.Find(id))!;
        Assert.Equal(FakeKeycloak.Access, session.Tokens.Access);
        Assert.Equal("old-id", session.Tokens.Id);
    }

    [Fact]
    public async Task Two_concurrent_calls_refresh_once()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await t.Send(HttpMethod.Post, "/lab/expire-access", id, csrf: false)).StatusCode);
        t.Keycloak.TokenDelay = TimeSpan.FromMilliseconds(300);

        var answers = await Task.WhenAll(t.WhoAmI(id), t.WhoAmI(id));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        Assert.Equal(1, t.Refreshes);
        Assert.Equal(2, t.Gateway.Calls.Count);
        Assert.All(t.Gateway.Calls, c => Assert.Equal($"Bearer {FakeKeycloak.Access}", c.Authorization));
    }

    [Fact]
    public async Task Expire_access_during_a_refresh_waits_for_it_and_keeps_the_rotated_token()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromSeconds(10));
        t.Keycloak.TokenDelay = TimeSpan.FromMilliseconds(500);

        var call = t.WhoAmI(id);
        await t.RefreshInFlight();
        var expired = await t.Send(HttpMethod.Post, "/lab/expire-access", id, csrf: false);
        await call;

        // The expiry came after the refresh (not lost under its write), on top of the rotated tokens.
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        var session = (await t.Store.Find(id))!;
        Assert.Equal(FakeKeycloak.Refresh, session.Tokens.Refresh);
        Assert.True(session.Tokens.AccessExpires <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Refused_refresh_ends_the_session_with_401()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromSeconds(10));
        t.Keycloak.RefreshError = "invalid_grant";

        Assert.Equal(HttpStatusCode.Unauthorized, (await t.WhoAmI(id)).StatusCode);
        Assert.Null(await t.Store.Find(id));
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Refresh refused (Session not active): session ended"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await t.WhoAmI(id)).StatusCode);
        Assert.Equal(1, t.Refreshes);
        Assert.Empty(t.Gateway.Calls);
    }

    [Fact]
    public async Task Refresh_that_fails_otherwise_is_502_and_keeps_the_session()
    {
        await using var t = new Setup();
        var id = await t.SignedIn(TimeSpan.FromSeconds(10));
        t.Keycloak.RefreshError = "server_error";

        Assert.Equal(HttpStatusCode.BadGateway, (await t.WhoAmI(id)).StatusCode);
        Assert.Equal("old-refresh", (await t.Store.Find(id))!.Tokens.Refresh);
        Assert.Empty(t.Gateway.Calls);
    }

    [Fact]
    public async Task Lab_routes_need_the_cookie()
    {
        await using var t = new Setup();
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Send(HttpMethod.Get, "/lab/session-tokens", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Send(HttpMethod.Post, "/lab/expire-access", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Send(HttpMethod.Get, "/lab/session-tokens", "never-issued")).StatusCode);

        var id = await t.SignedIn(TimeSpan.FromMinutes(5));
        var tokens = await (await t.Send(HttpMethod.Get, "/lab/session-tokens", id, csrf: false))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("old-access", tokens.GetProperty("access").GetString());
        Assert.Equal("old-refresh", tokens.GetProperty("refresh").GetString());
        Assert.Equal("old-id", tokens.GetProperty("id").GetString());

        var expired = await t.Send(HttpMethod.Post, "/lab/expire-access", id, csrf: false);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        Assert.True((await t.Store.Find(id))!.Tokens.AccessExpires <= DateTimeOffset.UtcNow);
    }
}
