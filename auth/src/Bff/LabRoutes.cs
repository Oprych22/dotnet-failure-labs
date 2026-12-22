namespace Lab.Bff;

/// Routes that exist only so the lab's page can show a theft and a refresh. They would never exist in production:
/// a BFF's whole point is that tokens do not leave it. Each needs the cookie; neither needs X-CSRF.
public static class LabRoutes
{
    public static void MapLabRoutes(this WebApplication app)
    {
        // Lab only, for the page: the session's tokens, as a thief who stole the BFF's store would hold them.
        app.MapGet("/lab/session-tokens", async (HttpContext ctx, Api api) =>
            await api.FromCookie(ctx) is { } s
                ? Results.Json(new { access = s.Tokens.Access, refresh = s.Tokens.Refresh, id = s.Tokens.Id })
                : Results.Unauthorized());

        // Lab only, for the page: the stored access token runs out now, so the next API call refreshes without
        // waiting five minutes.
        app.MapPost("/lab/expire-access", async (HttpContext ctx, Api api) =>
            await api.FromCookie(ctx) is { } s && await api.ExpireAccess(s.Id) ? Results.Ok() : Results.Unauthorized());
    }
}
