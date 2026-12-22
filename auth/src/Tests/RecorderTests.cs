using System.Net;
using System.Text;
using System.Text.Json;
using Lab.Scenario;

namespace Lab.Tests;

/// The scenario's Recorder: what it shows of each call, and what it never shows.
public class RecorderTests
{
    private sealed class Answering(HttpStatusCode status, string body, string type = "application/json")
        : HttpMessageHandler
    {
        public string? SentBody;
        public string? SentAuthorization;
        public string? WwwAuthenticate;
        public string? SetCookie;
        public string? Location;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            SentBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            SentAuthorization = request.Headers.Authorization?.ToString();
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type) };
            if (WwwAuthenticate != null)
                response.Headers.TryAddWithoutValidation("WWW-Authenticate", WwwAuthenticate);
            if (SetCookie != null)
                response.Headers.TryAddWithoutValidation("Set-Cookie", SetCookie);
            if (Location != null)
                response.Headers.TryAddWithoutValidation("Location", Location);
            return response;
        }
    }

    private static string Text(object? value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task A_bearer_token_sent_is_decoded_into_jwt()
    {
        var token = TestTokens.Make("payments-api", sub: "priya-id", groups: ["approver"]);
        var recorder = new Recorder(new HttpClient(new Answering(HttpStatusCode.OK, """{"ok":true}""")));

        var answer = await recorder.Json(HttpMethod.Get, "http://gateway:8080/whoami", token);

        Assert.Equal(200, answer.Status);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal(("scenario", "gateway", "GET", "/whoami", 200), (call.From, call.To, call.Method, call.Path, call.Status));
        Assert.NotNull(call.Jwt);
        Assert.Equal("priya-id", call.Jwt!.Value.GetProperty("sub").GetString());
        Assert.Equal("approver", call.Jwt.Value.GetProperty("groups")[0].GetString());
        Assert.Contains($"Bearer {token}", Text(call.Request));
        Assert.True(answer.Json!.Value.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Passwords_and_client_secrets_in_a_form_are_sent_but_never_shown()
    {
        var access = TestTokens.Make("payments-api", sub: "sam-id");
        var keycloak = new Answering(HttpStatusCode.OK, Text(new { access_token = access, expires_in = 300 }));
        var recorder = new Recorder(new HttpClient(keycloak));

        await recorder.Form("http://keycloak:8080/realms/lab/protocol/openid-connect/token", new()
        {
            ["grant_type"] = "password",
            ["client_id"] = "payments-web",
            ["username"] = "sam",
            ["password"] = "s3cret-pw",
            ["client_secret"] = "s3cret-cs",
        });

        Assert.Contains("password=s3cret-pw", keycloak.SentBody);
        Assert.Contains("client_secret=s3cret-cs", keycloak.SentBody);
        var call = Assert.Single(recorder.Calls);
        var shown = Text(call);
        Assert.DoesNotContain("s3cret", shown);
        Assert.Contains("\"password\":\"(hidden)\"", shown);
        Assert.Contains("\"client_secret\":\"(hidden)\"", shown);
        Assert.Contains("\"grant_type\":\"password\"", shown);
        Assert.Contains("\"username\":\"sam\"", shown);
    }

    [Fact]
    public async Task A_token_received_is_decoded_into_jwt()
    {
        var access = TestTokens.Make("payments-api", sub: "sam-id");
        var recorder = new Recorder(new HttpClient(new Answering(HttpStatusCode.OK,
            Text(new { access_token = access, expires_in = 300 }))));

        await recorder.Form("http://keycloak:8080/realms/lab/protocol/openid-connect/token",
            new() { ["grant_type"] = "password" });

        Assert.Equal("sam-id", recorder.Calls[0].Jwt!.Value.GetProperty("sub").GetString());
        Assert.Null(recorder.Calls[0].Request.GetValueOrDefault("headers"));
    }

    [Fact]
    public async Task A_bearer_that_is_not_a_jwt_has_no_jwt_and_a_401_keeps_its_reason_header()
    {
        var gateway = new Answering(HttpStatusCode.Unauthorized, "", "text/plain")
        {
            WwwAuthenticate = "Bearer error=\"invalid_token\", error_description=\"The token expired\"",
        };
        var recorder = new Recorder(new HttpClient(gateway));

        var answer = await recorder.Json(HttpMethod.Post, "http://gateway:8080/payments", "not-a-jwt",
            new { amount = 5000, currency = "GBP" });

        Assert.Equal(401, answer.Status);
        Assert.Null(answer.Json);
        var call = recorder.Calls[0];
        Assert.Null(call.Jwt);
        Assert.Contains("The token expired", Text(call.Response));
        Assert.Contains("\"amount\":5000", Text(call.Request));
        Assert.Equal("""{"amount":5000,"currency":"GBP"}""", gateway.SentBody);
    }

    [Fact]
    public async Task No_token_sends_no_authorization()
    {
        var gateway = new Answering(HttpStatusCode.Unauthorized, "");
        var recorder = new Recorder(new HttpClient(gateway));

        await recorder.Json(HttpMethod.Post, "http://gateway:8080/payments", null, new { amount = 1 });

        Assert.Null(gateway.SentAuthorization);
        Assert.Null(recorder.Calls[0].Jwt);
    }

    private sealed class Down : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("Connection refused (ledger:8080)");
    }

    [Fact]
    public async Task A_call_that_gets_no_answer_is_recorded_with_status_0_and_why()
    {
        var recorder = new Recorder(new HttpClient(new Down()));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            recorder.Json(HttpMethod.Post, "http://ledger:8080/entries", "not-a-jwt", new { amount = 1 }));

        var call = Assert.Single(recorder.Calls);
        Assert.Equal(("ledger", "/entries", 0), (call.To, call.Path, call.Status));
        Assert.Contains("Connection refused", Text(call.Response));
        Assert.Contains("\"amount\":1", Text(call.Request));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("client_secret")]
    [InlineData("Client-Secret")]
    [InlineData("PASSWORD")]
    public void Shown_hides_every_spelling(string key)
    {
        var shown = Recorder.Shown(new Dictionary<string, string> { [key] = "x", ["client_id"] = "c" });
        Assert.Equal(Recorder.Hidden, shown[key]);
        Assert.Equal("c", shown["client_id"]);
    }

    [Fact]
    public void Decode_reads_the_payload_of_a_jwt_only()
    {
        Assert.Null(Recorder.Decode(null));
        Assert.Null(Recorder.Decode("a.b"));
        Assert.Null(Recorder.Decode("a.!!!.c"));
        var token = TestTokens.Make("ledger", azp: "approvals-svc");
        Assert.Equal("approvals-svc", Recorder.Decode(token)!.Value.GetProperty("azp").GetString());
    }

    [Fact]
    public async Task Browser_calls_show_cookies_and_location()
    {
        var bff = new Answering(HttpStatusCode.Found, "")
        {
            SetCookie = "lab-session=abc123; path=/; httponly; samesite=lax",
            Location = "http://localhost:8117/realms/lab/auth?state=1",
        };
        var recorder = new Recorder(new HttpClient(bff));
        var request = new HttpRequestMessage(HttpMethod.Post, "http://bff:8080/api/payments");
        request.Headers.TryAddWithoutValidation("Cookie", "lab-session=old");
        request.Headers.TryAddWithoutValidation("X-CSRF", "1");

        var answer = await recorder.Send("browser", new HttpClient(bff), request, null);

        Assert.Equal("http://localhost:8117/realms/lab/auth?state=1", answer.Location);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal(("browser", "bff", 302), (call.From, call.To, call.Status));
        Assert.Contains("\"Cookie\":\"lab-session=old\"", Text(call.Request));
        Assert.Contains("\"X-CSRF\":\"1\"", Text(call.Request));
        Assert.Contains("lab-session=abc123", Text(call.Response));
        Assert.Contains("\"Location\":\"http://localhost:8117", Text(call.Response));
        Assert.Null(call.Jwt);
    }

    [Fact]
    public async Task Login_form_password_is_hidden()
    {
        var keycloak = new Answering(HttpStatusCode.Found, "");
        var recorder = new Recorder(new HttpClient(keycloak));
        var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:8117/realms/lab/login-actions/authenticate")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "priya", ["password"] = "s3cret-pw" }),
        };

        await recorder.Send("browser", new HttpClient(keycloak), request,
            Recorder.Shown(new Dictionary<string, string> { ["username"] = "priya", ["password"] = "s3cret-pw" }));

        Assert.Contains("password=s3cret-pw", keycloak.SentBody);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal("keycloak", call.To);
        Assert.DoesNotContain("s3cret", Text(call));
        Assert.Contains("\"password\":\"(hidden)\"", Text(call));
    }

    [Fact]
    public async Task A_page_that_is_not_json_comes_back_as_html()
    {
        var recorder = new Recorder(new HttpClient(new Answering(HttpStatusCode.OK, "<form></form>", "text/html")));
        var answer = await recorder.Send("browser", new HttpClient(new Answering(HttpStatusCode.OK, "<form></form>", "text/html")),
            new HttpRequestMessage(HttpMethod.Get, "http://localhost:8117/x"), null);
        Assert.Equal("<form></form>", answer.Html);
        Assert.Null(answer.Json);
    }
}
