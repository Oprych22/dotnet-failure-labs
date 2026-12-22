using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lab.Approvals;

/// Keycloak said no, or could not be asked. The reason is Keycloak's own words, for the log.
public sealed class CannotExchange(string why) : Exception(why);

/// Swaps the user's access token for one made for the ledger (RFC 8693 token exchange): same user, but audience
/// ledger and issued to approvals-svc. Approvals authenticates as itself; Keycloak decides if it may.
public sealed class TokenExchange(HttpClient keycloak, string clientId, string? secret)
{
    /// Keycloak only exchanges a token that names the exchanging client in its audience.
    public static bool Exchangeable(ClaimsPrincipal user) => user.FindAll("aud").Any(c => c.Value == "approvals-svc");

    /// Not cached: each approval is one user's token, used once.
    public async Task<string> ForLedger(string subjectToken)
    {
        try
        {
            using var response = await keycloak.PostAsync("/realms/lab/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
                    ["client_id"] = clientId,
                    ["client_secret"] = secret ?? "",
                    ["subject_token"] = subjectToken,
                    ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
                    ["audience"] = "ledger",
                }));
            if (!response.IsSuccessStatusCode)
                throw new CannotExchange($"Keycloak answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            var answer = await response.Content.ReadFromJsonAsync<Answer>();
            return string.IsNullOrEmpty(answer?.AccessToken)
                ? throw new CannotExchange("Keycloak's answer has no access_token")
                : answer.AccessToken;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new CannotExchange($"could not ask Keycloak: {e.Message}");
        }
    }

    private sealed record Answer([property: JsonPropertyName("access_token")] string? AccessToken);
}
