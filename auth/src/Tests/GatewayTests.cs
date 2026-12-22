using System.Net;
using System.Net.Http.Headers;
using Lab.Gateway;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Forwarder;

namespace Lab.Tests;

public class GatewayTests
{
    private static async Task<(HttpStatusCode, string, IReadOnlyCollection<string>)> Send(
        HttpMethod method, string path, string? token)
    {
        // No real backends: every forwarded call is answered with the name of the host YARP picked.
        await using var app = new LabFactory<Entry>(s => s.AddSingleton<IForwarderHttpClientFactory, NameTheHost>());
        var client = app.CreateClient();
        var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { amount = 5000, currency = "GBP" });
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), app.Logs.Lines.ToArray());
    }

    private static Task<(HttpStatusCode, string, IReadOnlyCollection<string>)> Post(string? token) =>
        Send(HttpMethod.Post, "/payments", token);

    [Fact]
    public async Task No_token_is_401_and_says_so()
    {
        var (status, _, logs) = await Post(null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(logs, l => l.Contains("401 at the gateway: no token"));
    }

    [Fact]
    public async Task Wrong_audience_is_401_and_says_so()
    {
        var (status, _, logs) = await Post(TestTokens.Make(audience: "ledger", azp: "approvals-svc"));
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(logs, l => l.Contains("401 at the gateway: wrong audience"));
    }

    [Fact]
    public async Task Expired_token_is_401_and_says_so()
    {
        var (status, _, logs) = await Post(TestTokens.Make("payments-api", expires: DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(logs, l => l.Contains("401 at the gateway: expired"));
    }

    [Fact]
    public async Task Valid_token_is_let_through()
    {
        var (status, body, logs) = await Post(TestTokens.Make("payments-api"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("payments", body);
        Assert.DoesNotContain(logs, l => l.Contains("401 at the gateway"));
    }

    [Theory]
    [InlineData("POST", "/payments", "payments")]
    [InlineData("GET", "/payments/d9fdd75f-2bc1-4e67-8673-1c2ac7a4aa6c", "payments")]
    [InlineData("POST", "/payments/d9fdd75f-2bc1-4e67-8673-1c2ac7a4aa6c/approve", "approvals")]
    [InlineData("GET", "/whoami", "approvals")]
    public async Task Each_path_goes_to_its_service(string method, string path, string service)
    {
        var (status, body, _) = await Send(new HttpMethod(method), path, TestTokens.Make("payments-api"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(service, body);
    }
}

/// Stands in for the network: answers 200 with the destination's host name (payments or approvals).
public sealed class NameTheHost : IForwarderHttpClientFactory
{
    public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => new(new Handler());

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.Host),
            });
    }
}
