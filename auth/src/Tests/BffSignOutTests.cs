using System.Net;
using System.Text.Json;
using System.Web;
using Lab.Bff;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

public class BffSignOutTests
{
    private sealed class Setup : IAsyncDisposable
    {
        public FakeKeycloak Keycloak { get; } = new();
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
            });
            Client = App.CreateClient(new() { AllowAutoRedirect = false });
        }

        public Task<string> SignedIn()
        {
            var now = DateTimeOffset.UtcNow;
            return Store.Create(new Tokens("the-access", "the-refresh", "the-id-token", now.AddMinutes(5), now.AddMinutes(30)));
        }

        public async Task RefreshInFlight()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Keycloak.TokenForms.Count == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the refresh never started");
                await Task.Delay(10);
            }
        }

        public Task<HttpResponseMessage> Logout(string? session, bool csrf = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/logout");
            if (session != null)
                request.Headers.Add("Cookie", $"{SignIn.CookieName}={session}");
            if (csrf)
                request.Headers.Add("X-CSRF", "1");
            return Client.SendAsync(request);
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    [Fact]
    public async Task Logout_deletes_the_session_revokes_and_expires_the_cookie()
    {
        await using var t = new Setup();
        var id = await t.SignedIn();

        var response = await t.Logout(id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await t.Store.Find(id));
        var revoke = HttpUtility.ParseQueryString(Assert.Single(t.Keycloak.RevokeForms));
        Assert.Equal("the-refresh", revoke["token"]);
        Assert.Equal("refresh_token", revoke["token_type_hint"]);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Equal($"{SignIn.CookieName}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; samesite=strict; httponly", cookie);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("revoked").GetBoolean());
    }

    [Fact]
    public async Task Logout_when_revoke_fails_still_ends_the_session_and_says_revoked_false()
    {
        await using var t = new Setup();
        var id = await t.SignedIn();
        t.Keycloak.RevokeThrows = true;

        var response = await t.Logout(id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await t.Store.Find(id));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("revoked").GetBoolean());
        Assert.StartsWith("http://localhost:8117/", body.GetProperty("endSession").GetString());
        Assert.Contains("expires=Thu, 01 Jan 1970", Assert.Single(response.Headers.GetValues("Set-Cookie")));
        Assert.Contains(t.App.Logs.Lines, l => l.StartsWith("Revoke failed:"));

        // A revoke answered with an error is the same: revoked false, session gone.
        t.Keycloak.RevokeThrows = false;
        t.Keycloak.RevokeFails = true;
        var id2 = await t.SignedIn();
        var body2 = await (await t.Logout(id2)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body2.GetProperty("revoked").GetBoolean());
        Assert.Null(await t.Store.Find(id2));
        Assert.Equal(2, t.App.Logs.Lines.Count(l => l.StartsWith("Revoke failed:")));
    }

    [Fact]
    public async Task Logout_during_a_refresh_waits_for_it_and_revokes_the_rotated_token()
    {
        await using var t = new Setup();
        var now = DateTimeOffset.UtcNow;
        var id = await t.Store.Create(new Tokens("old-access", "old-refresh", "old-id", now.AddSeconds(10), now.AddMinutes(30)));
        t.Keycloak.TokenDelay = TimeSpan.FromMilliseconds(500);

        var refresh = t.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/whoami")
        {
            Headers = { { "Cookie", $"{SignIn.CookieName}={id}" }, { "X-CSRF", "1" } },
        });
        await t.RefreshInFlight();
        var response = await t.Logout(id);
        await refresh;

        // The rotated token is the live one at Keycloak, so that is the one revoked; and no session comes back.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var revoke = HttpUtility.ParseQueryString(Assert.Single(t.Keycloak.RevokeForms));
        Assert.Equal(FakeKeycloak.Refresh, revoke["token"]);
        Assert.Null(await t.Store.Find(id));
    }

    [Fact]
    public async Task Logout_without_csrf_header_is_403_and_keeps_the_session()
    {
        await using var t = new Setup();
        var id = await t.SignedIn();

        var response = await t.Logout(id, csrf: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotNull(await t.Store.Find(id));
        Assert.Empty(t.Keycloak.RevokeForms);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Logout(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Logout("never-issued")).StatusCode);
    }

    [Fact]
    public async Task End_session_url_has_hint_redirect_and_client()
    {
        await using var t = new Setup();
        var id = await t.SignedIn();

        var body = await (await t.Logout(id)).Content.ReadFromJsonAsync<JsonElement>();

        var url = new Uri(body.GetProperty("endSession").GetString()!);
        Assert.Equal("localhost:8117", url.Authority);
        Assert.Equal("/realms/lab/protocol/openid-connect/logout", url.AbsolutePath);
        var q = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("the-id-token", q["id_token_hint"]);
        Assert.Equal("http://bff:8080/signed-out", q["post_logout_redirect_uri"]);
        Assert.Equal("payments-bff", q["client_id"]);
        Assert.Contains("post_logout_redirect_uri=http%3A%2F%2Fbff%3A8080%2Fsigned-out", url.Query);
    }
}
