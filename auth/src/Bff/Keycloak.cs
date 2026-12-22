using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lab.Bff;

public record Endpoints(string Authorize, string Token, string Revoke, string EndSession);

public record Tokens(string Access, string Refresh, string Id, DateTimeOffset AccessExpires, DateTimeOffset RefreshExpires);

/// Keycloak refused the grant (invalid_grant): a bad, used or expired code, a wrong PKCE verifier, or a dead refresh token.
public class TokenRefused(string error) : Exception(error);

/// Keycloak refused the refresh token: the session behind it is over.
public sealed class RefreshRefused(string error) : TokenRefused(error);

/// The BFF's side of the conversation with Keycloak. It is a confidential client (payments-bff), so every call to the
/// token and revocation endpoints carries its secret.
public sealed class Keycloak(HttpClient http, string secret, TimeProvider? clock = null)
{
    public const string ClientId = "payments-bff";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private Endpoints? _endpoints;

    /// Discovery (OIDC Discovery 4). The browser-facing endpoints (authorize, end session) keep the host discovery
    /// gives them: the browser must reach it.
    public async Task<Endpoints> Discover()
    {
        if (_endpoints != null)
            return _endpoints;
        var doc = await http.GetFromJsonAsync<JsonElement>("/realms/lab/.well-known/openid-configuration");
        string Get(string name) => doc.GetProperty(name).GetString()!;
        return _endpoints = new Endpoints(Get("authorization_endpoint"), Get("token_endpoint"),
            Get("revocation_endpoint"), Get("end_session_endpoint"));
    }

    /// RFC 6749 4.1.3, with the PKCE verifier (RFC 7636 4.5): the code is worth nothing without it.
    public Task<Tokens> Swap(string code, string verifier, string redirectUri) => Token(new()
    {
        ["grant_type"] = "authorization_code",
        ["code"] = code,
        ["code_verifier"] = verifier,
        ["redirect_uri"] = redirectUri,
    });

    /// RFC 6749 6: a new access token for the refresh token. invalid_grant means the refresh token is dead.
    public async Task<Tokens> Refresh(string refreshToken)
    {
        try
        {
            return await Token(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken });
        }
        catch (TokenRefused e)
        {
            throw new RefreshRefused(e.Message);
        }
    }

    /// RFC 7009: ask Keycloak to end the refresh token (and the session with it). False if it could not be done.
    public async Task<bool> Revoke(string refreshToken)
    {
        try
        {
            using var response = await http.PostAsync(BackChannel((await Discover()).Revoke), Form(new()
            {
                ["token"] = refreshToken,
                ["token_type_hint"] = "refresh_token",
            }));
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task<Tokens> Token(Dictionary<string, string> form)
    {
        using var response = await http.PostAsync(BackChannel((await Discover()).Token), Form(form));
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadFromJsonAsync<Failure>();
            if (err?.Error == "invalid_grant")
                throw new TokenRefused(err.Description ?? err.Error);
            throw new HttpRequestException($"Keycloak answered {(int)response.StatusCode} at the token endpoint: {err?.Error}");
        }
        var t = await response.Content.ReadFromJsonAsync<Answer>()
            ?? throw new HttpRequestException("Keycloak's token answer is empty");
        var now = _clock.GetUtcNow();
        return new Tokens(t.AccessToken, t.RefreshToken, t.IdToken ?? "", now.AddSeconds(t.ExpiresIn),
            now.AddSeconds(t.RefreshExpiresIn));
    }

    private FormUrlEncodedContent Form(Dictionary<string, string> form)
    {
        form["client_id"] = ClientId;
        form["client_secret"] = secret; // RFC 6749 2.3.1: the client authenticates itself, the browser never sees this
        return new FormUrlEncodedContent(form);
    }

    /// The BFF calls Keycloak over the lab network, never through the browser's address. Discovery names some
    /// endpoints on the browser-facing host (localhost:8117, which this container need not route to), so only the
    /// path is kept and sent to the address the HttpClient already has.
    private static string BackChannel(string endpoint) => new Uri(endpoint).AbsolutePath;

    private sealed record Answer(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_expires_in")] int RefreshExpiresIn);

    private sealed record Failure(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? Description);
}
