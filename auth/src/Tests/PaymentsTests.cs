using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lab.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Tests;

public class PaymentsTests
{
    [Fact]
    public async Task CreatedBy_and_org_come_from_the_token_not_the_body()
    {
        var store = new MemoryPaymentStore();
        await using var app = new LabFactory<Entry>(s => s.AddSingleton<IPaymentStore>(store));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.Make("payments-api", sub: TestTokens.Sam, org: "acme"));

        var response = await client.PostAsJsonAsync("/payments",
            new { amount = 5000m, currency = "GBP", createdBy = "mallory", org = "globex" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(TestTokens.Sam, body.GetProperty("createdBy").GetString());
        Assert.Equal("acme", body.GetProperty("org").GetString());
        var stored = Assert.Single(store.Rows);
        Assert.Equal(TestTokens.Sam, stored.CreatedBy);
        Assert.Equal("acme", stored.Org);
    }
}

public class PaymentsFailClosedTests
{
    [Fact]
    public async Task Token_without_org_is_403_and_says_so()
    {
        var store = new MemoryPaymentStore();
        await using var app = new LabFactory<Entry>(s => s.AddSingleton<IPaymentStore>(store));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.Make("payments-api", org: null));

        var response = await client.PostAsJsonAsync("/payments", new { amount = 5000m, currency = "GBP", org = "acme" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(store.Rows);
        Assert.Contains(app.Logs.Lines, l => l.Contains("403 at payments: the token has no org"));
    }
}

public sealed class MemoryPaymentStore : IPaymentStore
{
    public List<Payment> Rows { get; } = [];

    public Task Add(Payment payment)
    {
        Rows.Add(payment);
        return Task.CompletedTask;
    }

    public Task<Payment?> Find(Guid id) => Task.FromResult(Rows.FirstOrDefault(p => p.Id == id));
}
