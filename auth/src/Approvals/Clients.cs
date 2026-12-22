using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Lab.Approvals;

/// Payments, asked with the user's own token: Approvals sees only what the user could see.
public sealed class PaymentsClient(HttpClient payments)
{
    public async Task<Payment?> Find(Guid id, AuthenticationHeaderValue userToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/payments/{id}");
        request.Headers.Authorization = userToken;
        using var response = await payments.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Payment>();
    }
}

/// The ledger, never asked with the user's own token. With the user's token Approvals exchanges it for one made for
/// the ledger (the ledger reads the user from it); without, it uses a token it got for itself (approvals-svc) and
/// names the user in the body as onBehalfOf.
public sealed class LedgerClient(HttpClient ledger, ClientToken service, TokenExchange exchange, ILogger<LedgerClient> log)
{
    /// Writes the entry and returns it. Anything but a 201 with an entry id is an exception: the caller decides.
    public async Task<(Guid Id, JsonElement Entry)> Write(Guid paymentId, decimal amount, string onBehalfOf,
        string? userToken = null)
    {
        try
        {
            return await TryWrite(paymentId, amount, onBehalfOf, userToken);
        }
        catch (Exception e) when (e is not CannotExchange)
        {
            service.Forget(); // the token may be what went wrong: the next write gets a fresh one
            throw;
        }
    }

    private async Task<(Guid Id, JsonElement Entry)> TryWrite(Guid paymentId, decimal amount, string onBehalfOf,
        string? userToken = null)
    {
        var token = userToken is null ? await service.Get() : await exchange.ForLedger(userToken);
        log.LogInformation(userToken is null
            ? "Service token claims sent to the ledger: {Claims}"
            : "Exchanged token claims sent to the ledger: {Claims}", Claims(token));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/entries")
        {
            Content = userToken is null ? JsonContent.Create(new { paymentId, amount, onBehalfOf }) : JsonContent.Create(new { paymentId, amount }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await ledger.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.Created)
            throw new HttpRequestException($"the ledger answered {(int)response.StatusCode}");
        var entry = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (entry.GetProperty("id").GetGuid(), entry);
    }

    /// The middle part of the JWT, decoded: what the token says, without the signature that makes it usable.
    public static string Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
    }
}
