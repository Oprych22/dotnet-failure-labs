using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Lab.Bff;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

/// Stands in for Keycloak as the BFF sees it: discovery and the token and revocation endpoints.
public sealed class FakeKeycloak : HttpMessageHandler
{
    public List<string> TokenForms { get; } = [];
    public List<string> RevokeForms { get; } = [];
    public ConcurrentQueue<Uri> Calls { get; } = new();
    /// The nonce the ID token carries. Tests set it to the one /login sent, or to a wrong one.
    public string? IdNonce { get; set; }
    public string? RefreshError { get; set; }
    public string? CodeError { get; set; }
    /// When set, each token answer carries a new refresh token (Refresh-1, Refresh-2, ...), as Keycloak's rotation does.
    public bool Rotate { get; set; }
    /// When set, a refresh answer carries no id_token (OIDC Core 12.2 lets the server leave it out).
    public bool RefreshWithoutId { get; set; }
    private int _issued;
    public bool RevokeFails { get; set; }
    public bool RevokeThrows { get; set; }
    /// How long the token endpoint takes to answer: long enough for two calls to overlap.
    public TimeSpan TokenDelay { get; set; }

    public const string Access = "fake-access-token";
    public const string Refresh = "fake-refresh-token";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Calls.Enqueue(uri);
        switch (uri.AbsolutePath)
        {
            case "/realms/lab/.well-known/openid-configuration":
                // As F1 found it: browser-facing endpoints on the front host, the token endpoint on the back one.
                return Json(new
                {
                    authorization_endpoint = "http://localhost:8117/realms/lab/protocol/openid-connect/auth",
                    token_endpoint = "http://keycloak:8080/realms/lab/protocol/openid-connect/token",
                    revocation_endpoint = "http://localhost:8117/realms/lab/protocol/openid-connect/revoke",
                    end_session_endpoint = "http://localhost:8117/realms/lab/protocol/openid-connect/logout",
                });
            case "/realms/lab/protocol/openid-connect/token":
                var form = await request.Content!.ReadAsStringAsync(ct);
                lock (TokenForms)
                    TokenForms.Add(form);
                await Task.Delay(TokenDelay, ct);
                if (RefreshError != null && form.Contains("grant_type=refresh_token"))
                    return Json(new { error = RefreshError, error_description = "Session not active" }, HttpStatusCode.BadRequest);
                if (CodeError != null && form.Contains("grant_type=authorization_code"))
                    return Json(new { error = CodeError, error_description = "Code not valid" }, HttpStatusCode.BadRequest);
                return Json(new
                {
                    access_token = Access,
                    refresh_token = Rotate ? $"{Refresh}-{Interlocked.Increment(ref _issued)}" : Refresh,
                    id_token = RefreshWithoutId && form.Contains("grant_type=refresh_token") ? null : IdToken(),
                    expires_in = 300,
                    refresh_expires_in = 1800,
                });
            case "/realms/lab/protocol/openid-connect/revoke":
                RevokeForms.Add(await request.Content!.ReadAsStringAsync(ct));
                if (RevokeThrows)
                    throw new HttpRequestException("Connection refused");
                return new HttpResponseMessage(RevokeFails ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private string IdToken()
    {
        string Part(object o) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o)));
        return $"{Part(new { alg = "RS256" })}.{Part(new { sub = "priya-sub", nonce = IdNonce })}.signature";
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(o) };
}

public class BffSignInTests
{
    private const string Secret = "bff-test-secret";

    private sealed class Setup : IAsyncDisposable
    {
        public FakeKeycloak Fake { get; } = new();
        public MemorySessionStore Store { get; } = new();
        public LabFactory<Lab.Bff.Entry> App { get; }
        public HttpClient Client { get; }

        public Setup()
        {
            App = new LabFactory<Lab.Bff.Entry>(s =>
            {
                s.AddSingleton<ISessionStore>(Store);
                s.AddSingleton(new Lab.Bff.Keycloak(
                    new HttpClient(Fake) { BaseAddress = new Uri("http://keycloak:8080") }, Secret));
            });
            Client = App.CreateClient(new() { AllowAutoRedirect = false });
        }

        public async Task<(string State, string Nonce)> StartLogin()
        {
            var response = await Client.GetAsync("/login");
            var q = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
            Fake.IdNonce = q["nonce"];
            return (q["state"]!, q["nonce"]!);
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    /// True if the answer sets the session cookie (a refused callback may still clear the pre-login cookie).
    private static bool SetsSession(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Set-Cookie", out var set) && set.Any(c => c.StartsWith(SignIn.CookieName + "="));

    [Fact]
    public void Challenge_matches_RFC_7636_appendix_B()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            Pkce.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public void A_new_verifier_is_43_base64url_characters()
    {
        var v = Pkce.NewVerifier();
        Assert.Equal(43, v.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", v);
        Assert.NotEqual(v, Pkce.NewVerifier());
    }

    [Fact]
    public async Task Login_redirects_with_S256_challenge_state_and_nonce()
    {
        await using var t = new Setup();
        var response = await t.Client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("localhost:8117", location.Authority);
        Assert.Equal("/realms/lab/protocol/openid-connect/auth", location.AbsolutePath);
        var q = HttpUtility.ParseQueryString(location.Query);
        Assert.Equal("code", q["response_type"]);
        Assert.Equal("payments-bff", q["client_id"]);
        Assert.Equal("http://bff:8080/callback", q["redirect_uri"]);
        Assert.Equal("openid", q["scope"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(q["state"]));
        Assert.False(string.IsNullOrEmpty(q["nonce"]));
        var stored = await t.Store.TakeLogin(q["state"]!);
        Assert.NotNull(stored);
        Assert.Equal(q["nonce"], stored.Nonce);
        Assert.Equal(Pkce.Challenge(stored.Verifier), q["code_challenge"]);
        // The pre-login cookie holds the state, so the callback can tell the browser that started the sign-in.
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        var parts = cookie.Split(';').Select(p => p.Trim().ToLowerInvariant()).ToArray();
        Assert.Equal($"{SignIn.LoginCookieName}={q["state"]}".ToLowerInvariant(), parts[0]);
        Assert.Equal(["httponly", "max-age=300", "path=/callback", "samesite=lax"], parts.Skip(1).Order());
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Sign-in started"));
    }

    [Fact]
    public async Task Callback_with_unknown_state_is_400_and_makes_no_session()
    {
        await using var t = new Setup();
        var request = new HttpRequestMessage(HttpMethod.Get, "/callback?code=abc&state=never-issued");
        request.Headers.Add("Cookie", $"{SignIn.LoginCookieName}=never-issued");
        var response = await t.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unknown or used state", await response.Content.ReadAsStringAsync());
        Assert.False(SetsSession(response));
        Assert.Empty(t.Fake.TokenForms);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Callback refused: unknown or used state"));
    }

    [Fact]
    public async Task Callback_with_the_right_state_but_no_pre_login_cookie_is_400_and_makes_no_session()
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        // Another browser (the victim's) follows the attacker's callback URL: it never ran this /login.
        var other = t.App.CreateClient(new() { AllowAutoRedirect = false });
        var response = await other.GetAsync($"/callback?code=abc&state={state}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(SetsSession(response));
        Assert.Empty(t.Fake.TokenForms);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Callback refused: the state is not the one this browser's sign-in"));
    }

    [Fact]
    public async Task Callback_with_another_browsers_pre_login_cookie_is_400_and_makes_no_session()
    {
        await using var t = new Setup();
        var (attackerState, _) = await t.StartLogin();
        var victim = t.App.CreateClient(new() { AllowAutoRedirect = false });
        await victim.GetAsync("/login"); // the victim's own sign-in, with its own state in its cookie
        var response = await victim.GetAsync($"/callback?code=abc&state={attackerState}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(SetsSession(response));
        var set = response.Headers.GetValues("Set-Cookie").ToArray();
        // Refused or not, the pre-login cookie is cleared.
        Assert.Contains(set, c => c.StartsWith(SignIn.LoginCookieName + "=;") && c.Contains("path=/callback"));
        Assert.Empty(t.Fake.TokenForms);
    }

    [Theory]
    [InlineData("error=access_denied", "Keycloak answered access_denied")]
    [InlineData("", "no code")]
    public async Task Callback_without_a_code_is_400_with_its_own_reason(string query, string reason)
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        var response = await t.Client.GetAsync($"/callback?state={state}&{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(t.Fake.TokenForms);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains($"Callback refused: {reason}"));
        Assert.DoesNotContain(t.App.Logs.Lines, l => l.Contains("unknown or used state"));
    }

    [Fact]
    public async Task Callback_twice_with_the_same_state_is_400_the_second_time()
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        var first = await t.Client.GetAsync($"/callback?code=abc&state={state}");
        // The first callback cleared the pre-login cookie; a replay brings it back by hand to reach the state check.
        var again = new HttpRequestMessage(HttpMethod.Get, $"/callback?code=abc&state={state}");
        again.Headers.Add("Cookie", $"{SignIn.LoginCookieName}={state}");
        var second = await t.Client.SendAsync(again);
        Assert.Equal(HttpStatusCode.Found, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Single(t.Fake.TokenForms);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Callback refused: unknown or used state"));
    }

    [Fact]
    public async Task Callback_with_wrong_nonce_is_400()
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        t.Fake.IdNonce = "some-other-nonce";
        var response = await t.Client.GetAsync($"/callback?code=abc&state={state}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(SetsSession(response));
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Callback refused") && l.Contains("nonce"));
    }

    [Fact]
    public async Task Callback_sets_an_HttpOnly_SameSite_Strict_cookie_and_returns_no_token()
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        var response = await t.Client.GetAsync($"/callback?code=abc&state={state}");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);

        var cookies = response.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Contains(cookies, c => c.StartsWith(SignIn.LoginCookieName + "=;")); // the pre-login cookie, cleared
        var cookie = Assert.Single(cookies, c => c.StartsWith("lab-session="));
        var parts = cookie.Split(';').Select(p => p.Trim()).ToArray();
        Assert.Equal(["httponly", "path=/", "samesite=strict"], parts.Skip(1).Select(p => p.ToLowerInvariant()).Order());

        var everything = await response.Content.ReadAsStringAsync()
            + string.Join('\n', response.Headers.SelectMany(h => h.Value));
        Assert.DoesNotContain(FakeKeycloak.Access, everything);
        Assert.DoesNotContain(FakeKeycloak.Refresh, everything);
        Assert.DoesNotContain("signature", everything); // the ID token

        // The cookie is the id of a stored session, and the tokens are in the store.
        var id = parts[0]["lab-session=".Length..];
        var session = await t.Store.Find(id);
        Assert.Equal(FakeKeycloak.Refresh, session!.Tokens.Refresh);
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Code swapped for tokens for priya-sub"));
    }

    [Fact]
    public async Task Callback_when_keycloak_refuses_the_code_is_400_and_makes_no_session()
    {
        await using var t = new Setup();
        var (state, _) = await t.StartLogin();
        t.Fake.CodeError = "invalid_grant";
        var response = await t.Client.GetAsync($"/callback?code=used&state={state}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(SetsSession(response));
        Assert.Contains(t.App.Logs.Lines, l => l.Contains("Callback refused") && l.Contains("Code not valid"));
    }

    [Fact]
    public async Task Swap_sends_the_verifier_and_client_credentials()
    {
        await using var t = new Setup();
        var response = await t.Client.GetAsync("/login");
        var q = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
        t.Fake.IdNonce = q["nonce"];
        var verifier = (await t.Store.TakeLogin(q["state"]!))!.Verifier;
        await t.Store.SaveLogin(new PendingLogin(q["state"]!, q["nonce"]!, verifier, DateTimeOffset.UtcNow.AddMinutes(5)));

        await t.Client.GetAsync($"/callback?code=the-code&state={q["state"]}");

        var form = HttpUtility.ParseQueryString(Assert.Single(t.Fake.TokenForms));
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("the-code", form["code"]);
        Assert.Equal(verifier, form["code_verifier"]);
        Assert.Equal("http://bff:8080/callback", form["redirect_uri"]);
        Assert.Equal("payments-bff", form["client_id"]);
        Assert.Equal(Secret, form["client_secret"]);
        // Server to server: the swap goes to keycloak:8080 whatever host discovery named.
        Assert.All(t.Fake.Calls, c => Assert.Equal("keycloak", c.Host));
    }

    [Fact]
    public async Task Refresh_throws_RefreshRefused_on_invalid_grant()
    {
        var fake = new FakeKeycloak { RefreshError = "invalid_grant" };
        var keycloak = new Lab.Bff.Keycloak(new HttpClient(fake) { BaseAddress = new Uri("http://keycloak:8080") }, Secret);
        var e = await Assert.ThrowsAsync<RefreshRefused>(() => keycloak.Refresh("old"));
        Assert.Contains("Session not active", e.Message);
    }

    [Fact]
    public async Task Refresh_returns_new_tokens()
    {
        var fake = new FakeKeycloak { IdNonce = "n" };
        var clock = new FakeClock();
        var keycloak = new Lab.Bff.Keycloak(new HttpClient(fake) { BaseAddress = new Uri("http://keycloak:8080") }, Secret, clock);
        var t = await keycloak.Refresh("old");
        Assert.Equal(FakeKeycloak.Access, t.Access);
        Assert.Equal(clock.Now.AddSeconds(300), t.AccessExpires);
        Assert.Equal(clock.Now.AddSeconds(1800), t.RefreshExpires);
        var form = HttpUtility.ParseQueryString(Assert.Single(fake.TokenForms));
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("old", form["refresh_token"]);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Revoke_says_whether_it_worked(bool fails, bool throws, bool expected)
    {
        var fake = new FakeKeycloak { RevokeFails = fails, RevokeThrows = throws };
        var keycloak = new Lab.Bff.Keycloak(new HttpClient(fake) { BaseAddress = new Uri("http://keycloak:8080") }, Secret);
        Assert.Equal(expected, await keycloak.Revoke("rt"));
        var form = HttpUtility.ParseQueryString(Assert.Single(fake.RevokeForms));
        Assert.Equal("rt", form["token"]);
        Assert.Equal("refresh_token", form["token_type_hint"]);
        Assert.Equal(Secret, form["client_secret"]);
        Assert.All(fake.Calls, c => Assert.Equal("keycloak", c.Host));
    }

    [Fact]
    public async Task A_login_is_single_use_and_expires_after_five_minutes()
    {
        var clock = new FakeClock();
        var store = new MemorySessionStore(clock);
        await store.SaveLogin(new PendingLogin("s1", "n", "v", clock.Now.AddMinutes(5)));
        await store.SaveLogin(new PendingLogin("s2", "n", "v", clock.Now.AddMinutes(5)));
        Assert.NotNull(await store.TakeLogin("s1"));
        Assert.Null(await store.TakeLogin("s1"));
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Null(await store.TakeLogin("s2"));
    }

    [Fact]
    public async Task A_session_is_not_found_after_the_refresh_token_expires()
    {
        var clock = new FakeClock();
        var store = new MemorySessionStore(clock);
        var id = await store.Create(new Tokens("a", "r", "i", clock.Now.AddMinutes(5), clock.Now.AddMinutes(30)));
        Assert.Equal(43, id.Length);
        Assert.NotNull(await store.Find(id));
        clock.Now = clock.Now.AddMinutes(31);
        Assert.Null(await store.Find(id));
    }
}
