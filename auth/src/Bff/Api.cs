using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Lab.Bff;

/// The browser's API calls: cookie in, bearer token out. The browser never holds a token; the BFF adds it on the way
/// to the gateway, refreshing it first when it is about to run out.
public sealed class Api(ISessionStore store, Keycloak keycloak, TimeProvider clock, ILogger<Api> log)
{
    /// /api/{rest} goes to the gateway as /{rest}.
    public static readonly RouteConfig[] Routes =
    [
        new RouteConfig
        {
            RouteId = "api",
            ClusterId = "gateway",
            Match = new RouteMatch { Path = "/api/{**rest}" },
            Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = "/api" }],
        },
    ];

    public static readonly ClusterConfig[] Clusters =
    [
        new ClusterConfig
        {
            ClusterId = "gateway",
            Destinations = new Dictionary<string, DestinationConfig> { ["d1"] = new() { Address = "http://gateway:8080" } },
        },
    ];

    // One lock per session id, so only one refresh per session runs at a time. In this process only: the lab runs one BFF.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    /// The session the cookie names, or null (no cookie, unknown id, or expired).
    public async Task<Session?> FromCookie(HttpContext ctx) =>
        ctx.Request.Cookies[SignIn.CookieName] is { Length: > 0 } id ? await store.Find(id) : null;

    /// Runs before YARP forwards: the session, the CSRF header, a fresh access token. Answers 401, 403 or 502 itself
    /// when one is missing.
    public async Task Check(HttpContext ctx, Func<Task> next)
    {
        var session = await FromCookie(ctx);
        if (session == null)
        {
            log.LogWarning("API call refused: no session");
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // A custom header a cross-site form or link cannot add; with SameSite=Strict it is the second guard against CSRF.
        if (ctx.Request.Headers["X-CSRF"] != "1")
        {
            log.LogWarning("API call refused: no X-CSRF header");
            await Results.Json(new { error = "X-CSRF header required" }, statusCode: 403).ExecuteAsync(ctx);
            return;
        }

        try
        {
            session = await Fresh(session);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException)
        {
            // Keycloak unreachable or answering nonsense: the session is not to blame, so it stays.
            log.LogWarning("Refresh failed ({Error}): session kept", e.Message);
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }
        if (session == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        ctx.Items[typeof(Session)] = session;
        await next();
    }

    /// The session with an access token that has at least 30 s left, refreshing it if not; null if Keycloak refused
    /// the refresh token, which ends the session.
    public async Task<Session?> Fresh(Session s)
    {
        if (!NearExpiry(s))
            return s;

        var gate = Gate(s.Id);
        await gate.WaitAsync();
        try
        {
            // A call that waited here finds the token the first one stored, and uses it.
            var current = await store.Find(s.Id);
            if (current == null || !NearExpiry(current))
                return current;

            Tokens tokens;
            try
            {
                // RFC 6749 6. With rotation on (RFC 9700 4.14.2) the old refresh token dies here: a second refresh with
                // it would look like theft, hence one refresh per session at a time.
                tokens = await keycloak.Refresh(current.Tokens.Refresh);
            }
            catch (RefreshRefused e)
            {
                await store.Delete(s.Id);
                _locks.TryRemove(s.Id, out _);
                log.LogWarning("Refresh refused ({Error}): session ended", e.Message);
                return null;
            }

            // OIDC Core 12.2: a refresh answer may leave out the ID token; keep the one from sign-in (sign-out needs it).
            if (tokens.Id == "")
                tokens = tokens with { Id = current.Tokens.Id };
            // Update also moves the session's expiry to the new refresh token's.
            await store.Update(s.Id, tokens);
            log.LogInformation("Refreshed tokens for session {Short}: new refresh token", s.Id[..6]);
            return new Session(s.Id, tokens, tokens.RefreshExpires);
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim Gate(string id) => _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

    /// Ends the session under its gate, so a refresh in flight finishes first and cannot bring it back (Update on the
    /// memory store would). Returns the session as it was then, with the current refresh token to revoke; null if gone.
    public async Task<Session?> End(string id)
    {
        var gate = Gate(id);
        await gate.WaitAsync();
        try
        {
            var current = await store.Find(id);
            await store.Delete(id);
            return current;
        }
        finally
        {
            gate.Release();
            _locks.TryRemove(id, out _); // the session is over: its lock is not needed again
        }
    }

    /// Lab only: the stored access token runs out now. Under the session's gate like a refresh, so it cannot write
    /// the old refresh token back over a rotated one. False if the session is gone.
    public async Task<bool> ExpireAccess(string id)
    {
        var gate = Gate(id);
        await gate.WaitAsync();
        try
        {
            if (await store.Find(id) is not { } current)
                return false;
            await store.Update(id, current.Tokens with { AccessExpires = clock.GetUtcNow() });
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool NearExpiry(Session s) => s.Tokens.AccessExpires - clock.GetUtcNow() < TimeSpan.FromSeconds(30);

    /// The request YARP sends on: no cookie (the gateway has no use for it), and the session's access token as bearer.
    public static void SwapCookieForBearer(TransformBuilderContext builder) =>
        builder.AddRequestTransform(t =>
        {
            var session = (Session)t.HttpContext.Items[typeof(Session)]!;
            t.ProxyRequest.Headers.Remove("Cookie");
            t.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Tokens.Access);
            return ValueTask.CompletedTask;
        });
}
