using Microsoft.AspNetCore.WebUtilities;

namespace Lab.Bff;

public static class SignOut
{
    public const string SignedOutUri = "http://bff:8080/signed-out";

    public static void MapSignOut(this WebApplication app)
    {
        // POST, never GET, and the same guards as the API: another site must not be able to sign the user out.
        app.MapPost("/logout", async (HttpContext ctx, Api api, Keycloak keycloak, ILogger<Keycloak> log) =>
        {
            if (await api.FromCookie(ctx) is not { } session)
                return Results.Unauthorized();
            if (ctx.Request.Headers["X-CSRF"] != "1")
            {
                log.LogWarning("Logout refused: no X-CSRF header");
                return Results.Json(new { error = "X-CSRF header required" }, statusCode: 403);
            }

            // The session goes first: whatever happens at Keycloak, this browser is signed out of the BFF. What is
            // revoked is the refresh token as it is now: a refresh in flight may have rotated it since the read above.
            session = await api.End(session.Id) ?? session;

            // RFC 7009: revoking the refresh token also ends Keycloak's session (F6). A failure is logged, not fatal.
            var revoked = false;
            try
            {
                revoked = await keycloak.Revoke(session.Tokens.Refresh);
                if (!revoked)
                    log.LogWarning("Revoke failed: Keycloak did not confirm");
            }
            catch (Exception e)
            {
                log.LogWarning("Revoke failed: {Why}", e.Message);
            }

            // The ID token is the one token the browser sees, and only here: RP-Initiated Logout 1.0 section 2 asks for
            // it as id_token_hint in the URL the browser visits, so Keycloak knows whose session to end. It is an
            // identity token, not a credential for any API. (F7 only tried it with the hint, so the hint stays.)
            var endSession = QueryHelpers.AddQueryString((await keycloak.Discover()).EndSession, new Dictionary<string, string?>
            {
                ["id_token_hint"] = session.Tokens.Id,
                ["post_logout_redirect_uri"] = SignedOutUri,
                ["client_id"] = Keycloak.ClientId,
            });

            // Same attributes as at sign-in; Delete sets an expiry in the past, so the browser drops the cookie.
            ctx.Response.Cookies.Delete(SignIn.CookieName,
                new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
            log.LogInformation("Signed out session {Short}: revoked {Revoked}", session.Id[..6], revoked);
            return Results.Json(new { revoked, endSession });
        });
    }
}
