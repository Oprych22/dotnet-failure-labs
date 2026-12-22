using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Lab.Approvals;

/// A token Approvals gets for itself from Keycloak (client credentials: its client id and secret, no user).
/// Kept until RenewBefore its expiry, then fetched again.
public sealed class ClientToken(HttpClient keycloak, string clientId, string? secret, TimeProvider clock)
{
    public static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _current;

    /// Drops the kept token, so the next Get asks Keycloak again (after a call with it went wrong).
    public void Forget() => _current = null;

    public async Task<string> Get()
    {
        await _lock.WaitAsync();
        try
        {
            if (_current is { } c && clock.GetUtcNow() < c.Expires - RenewBefore)
                return c.Token;

            var asked = clock.GetUtcNow();
            using var response = await keycloak.PostAsync("/realms/lab/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = secret ?? "",
                }));
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync<TokenAnswer>();
            if (string.IsNullOrEmpty(answer?.AccessToken))
                throw new InvalidOperationException("Keycloak's answer has no access_token");
            _current = (answer.AccessToken, asked + TimeSpan.FromSeconds(answer.ExpiresIn));
            return answer.AccessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    private sealed record TokenAnswer(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
