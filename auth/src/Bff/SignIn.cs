using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Lab.Bff;

public static class SignIn
{
    public const string CookieName = "lab-session";
    public const string RedirectUri = "http://bff:8080/callback";
    public const string LoginCookieName = "lab-login";

    public static void MapSignIn(this WebApplication app)
    {
        app.MapGet("/health", () => "ok");
        app.MapGet("/", () => "Payments BFF");
        app.MapGet("/signed-out", () => "Signed out");

        app.MapGet("/login", async (Keycloak keycloak, ISessionStore store, TimeProvider clock, HttpResponse response,
            ILogger<Keycloak> log) =>
        {
            // RFC 6749 10.12: state ties the callback to this sign-in. OIDC Core 3.1.2.1: nonce ties the ID token to it.
            var login = new PendingLogin(SessionIds.New(), SessionIds.New(), Pkce.NewVerifier(),
                clock.GetUtcNow().AddMinutes(5));
            await store.SaveLogin(login);
            var url = QueryHelpers.AddQueryString((await keycloak.Discover()).Authorize, new Dictionary<string, string?>
            {
                ["response_type"] = "code",
                ["client_id"] = Keycloak.ClientId,
                ["redirect_uri"] = RedirectUri,
                ["scope"] = "openid",
                ["state"] = login.State,
                ["nonce"] = login.Nonce,
                ["code_challenge"] = Pkce.Challenge(login.Verifier),
                ["code_challenge_method"] = "S256",
            });
            // The state also goes in a pre-login cookie, so the callback only works in the browser that started this
            // sign-in (RFC 6749 10.12). SameSite=Lax, not Strict: the cookie must ride along on the top-level redirect
            // back from Keycloak, another site. Production also sets Secure, and a __Host- name (that needs Path=/).
            response.Cookies.Append(LoginCookieName, login.State, new CookieOptions
            {
                Path = "/callback", HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromMinutes(5),
            });
            log.LogInformation("Sign-in started");
            return Results.Redirect(url);
        });

        app.MapGet("/callback", async (string? code, string? state, string? error, Keycloak keycloak, ISessionStore store,
            HttpRequest request, HttpResponse response, ILogger<Keycloak> log) =>
        {
            IResult Refuse(string why, string error)
            {
                log.LogWarning("Callback refused: {Why}", why);
                return Results.Json(new { error }, statusCode: 400);
            }

            // The pre-login cookie is used once, whatever happens next.
            var started = request.Cookies[LoginCookieName];
            response.Cookies.Delete(LoginCookieName, new CookieOptions { Path = "/callback" });

            // RFC 6749 10.12: the state must be the one this browser's /login set, or someone else's sign-in is being
            // finished in this browser (login CSRF, or a stolen code injected).
            if (string.IsNullOrEmpty(state) || state != started)
                return Refuse("the state is not the one this browser's sign-in started with", "state not from this browser");

            // RFC 6749 10.12 and 4.1.2: an unknown, expired or already used state is refused. TakeLogin is single use.
            if (await store.TakeLogin(state) is not { } login)
                return Refuse("unknown or used state", "unknown or used state");

            // RFC 6749 4.1.2.1: Keycloak sends the browser back with error=... (access_denied, say) instead of a code.
            if (!string.IsNullOrEmpty(error))
                return Refuse($"Keycloak answered {error}", error);
            if (string.IsNullOrEmpty(code))
                return Refuse("no code", "no code");

            Tokens tokens;
            try
            {
                tokens = await keycloak.Swap(code, login.Verifier, RedirectUri);
            }
            catch (Exception e) when (e is TokenRefused or HttpRequestException or JsonException or TaskCanceledException)
            {
                return Refuse($"the code swap failed: {e.Message}", "the code swap failed");
            }

            // The lab checks only the nonce (OIDC Core 3.1.3.7 rule 11): it must be the one /login sent. The rest of 3.1.3.7 is
            // not done: the token is trusted because it came from Keycloak over the private lab network. Rule 6 lets a
            // client skip the signature only over TLS, which the lab does not have. A production client (ASP.NET Core's
            // OpenIdConnect handler, say) checks the signature, iss, aud, exp and nonce.
            var claims = Payload(tokens.Id);
            if (claims is null || !claims.Value.TryGetProperty("nonce", out var nonce) || nonce.GetString() != login.Nonce)
                return Refuse("the ID token's nonce is not the one sent", "nonce mismatch");

            var id = await store.Create(tokens);
            var sub = claims.Value.TryGetProperty("sub", out var s) ? s.GetString() : "?";
            log.LogInformation("Code swapped for tokens for {Sub}", sub);

            // The browser gets an opaque id and nothing else: HttpOnly (no script), SameSite=Strict (no cross-site sends).
            // Production also sets Secure and uses the __Host- prefix; the lab is plain http.
            response.Cookies.Append(CookieName, id,
                new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
            return Results.Redirect("/");
        });
    }

    private static JsonElement? Payload(string jwt)
    {
        try
        {
            return JsonDocument.Parse(WebEncoders.Base64UrlDecode(jwt.Split('.')[1])).RootElement;
        }
        catch (Exception e) when (e is FormatException or JsonException or IndexOutOfRangeException)
        {
            return null;
        }
    }
}
