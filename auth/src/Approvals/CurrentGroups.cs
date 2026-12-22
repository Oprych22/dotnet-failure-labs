using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Lab.Approvals;

/// Is this user in the `approver` group now? Asks Keycloak's admin API, not the token, and keeps each user's answer
/// for CacheFor. Within that window a change in Keycloak is not seen yet: that is the price of not asking every time.
public sealed class CurrentGroups(HttpClient keycloak, ClientToken reader, TimeProvider clock)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, (bool Approver, DateTimeOffset AskedAt)> _cache = new();

    public async Task<bool> IsApprover(string sub)
    {
        var now = clock.GetUtcNow();
        if (_cache.TryGetValue(sub, out var hit) && now - hit.AskedAt < CacheFor)
            return hit.Approver;

        var approver = await AskKeycloak(sub);
        _cache[sub] = (approver, now);
        return approver;
    }

    // Fail closed: if Keycloak cannot be asked, the caller gets an exception, never a "yes". Failures are not cached.
    private async Task<bool> AskKeycloak(string sub)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"/admin/realms/lab/users/{Uri.EscapeDataString(sub)}/groups");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await reader.Get());
            using var response = await keycloak.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new CannotCheckGroups($"Keycloak answered {(int)response.StatusCode}");
            var groups = await response.Content.ReadFromJsonAsync<List<Group>>() ?? [];
            return groups.Any(g => g.Name == "approver");
        }
        catch (Exception e) when (e is not CannotCheckGroups)
        {
            throw new CannotCheckGroups($"Keycloak could not be reached ({e.GetType().Name})", e);
        }
    }

    private sealed record Group(string Name);
}

public sealed class CannotCheckGroups(string why, Exception? inner = null) : Exception(why, inner);
