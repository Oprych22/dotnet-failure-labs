using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Lab.Scenario;

/// One HTTP call the scenario made, as the page shows it. Jwt is the decoded payload of the token the call carried,
/// or of the one it got back; null if neither.
public sealed record Call(string From, string To, string Method, string Path, int Status,
    Dictionary<string, object?> Request, Dictionary<string, object?> Response, JsonElement? Jwt);

/// What came back: the status and, if the body was JSON, the body. Otherwise Html holds the raw text (a login page
/// to read a form from); Location is where a redirect points, as the server wrote it.
public sealed record Answer(int Status, JsonElement? Json, string? Location = null, string? Html = null)
{
    public string Text(string name) =>
        Json is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()
            : "";
}

/// Sends the scenario's calls and writes each one down. The page shows every call, so this is also where secrets
/// stop: a password or client secret is sent to Keycloak but shown as "(hidden)". Tokens are shown: they are the
/// subject of the lab, and they last five minutes.
public sealed class Recorder(HttpClient http)
{
    public const string Hidden = "(hidden)";
    private static readonly string[] SecretKeys = ["password", "clientsecret"];
    private static readonly string[] HeadersShown = ["WWW-Authenticate", "Location"];
    private static readonly string[] BrowserHeadersShown = ["Cookie", "X-CSRF"];
    private static readonly string[] BrowserResponseHeadersShown = ["Set-Cookie", "Location"];

    /// A browser's cookie jar adds the Cookie header below the request, where the recorder cannot see it, so the
    /// Browser also leaves the header's text here for the page to show.
    public static readonly HttpRequestOptionsKey<string> CookiesSent = new("cookies-sent");

    private const string Scenario = "scenario";
    private const string KeycloakFrontHost = "localhost"; // the host the browser sees Keycloak on (KC_HOSTNAME)

    public List<Call> Calls { get; } = [];

    /// A call with an optional Bearer token and an optional JSON body.
    public Task<Answer> Json(HttpMethod method, string url, string? bearer, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null)
            request.Content = JsonContent.Create(body);
        return Send(Scenario, http, request, body == null ? null : JsonSerializer.SerializeToElement(body));
    }

    /// A form post (Keycloak's token endpoint). The form is sent as it is and shown with its secrets hidden.
    public Task<Answer> Form(string url, Dictionary<string, string> form) =>
        Send(Scenario, http, new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) },
            Shown(form));

    /// Sends one call on `client` as `from` ("scenario", "browser", "thief") and writes it down. The one place a
    /// call is sent and recorded. The scenario's own calls show their Bearer token; a browser's or thief's show the
    /// request's Cookie and X-CSRF and the response's Set-Cookie and Location, and a browser's has no JWT.
    public async Task<Answer> Send(string from, HttpClient client, HttpRequestMessage request, object? shownBody)
    {
        using (request)
        {
            var uri = request.RequestUri!;
            var bearer = request.Headers.Authorization is { Scheme: "Bearer" } a ? a.Parameter : null;
            var fromBrowser = from != Scenario;
            var to = uri.Host == KeycloakFrontHost ? "keycloak" : uri.Host;
            var shownRequest = new Dictionary<string, object?>();
            var shownHeaders = new Dictionary<string, string>();
            if (bearer != null)
                shownHeaders["Authorization"] = $"Bearer {bearer}";
            if (fromBrowser)
                foreach (var name in BrowserHeadersShown)
                    if (request.Headers.TryGetValues(name, out var values))
                        shownHeaders[name] = string.Join("; ", values);
            if (fromBrowser && !shownHeaders.ContainsKey("Cookie") && request.Options.TryGetValue(CookiesSent, out var jar)
                && jar.Length > 0)
                shownHeaders["Cookie"] = jar;
            if (shownHeaders.Count > 0)
                shownRequest["headers"] = shownHeaders;
            if (shownBody != null)
                shownRequest["body"] = shownBody;

            HttpResponseMessage sent;
            try
            {
                sent = await client.SendAsync(request);
            }
            catch (Exception e)
            {
                // No answer at all: the page still shows the call, with status 0 and why.
                Calls.Add(new Call(from, to, request.Method.Method, uri.PathAndQuery, 0, shownRequest,
                    new Dictionary<string, object?> { ["error"] = e.Message }, Decode(bearer)));
                throw;
            }
            using var response = sent;
            var text = await response.Content.ReadAsStringAsync();
            JsonElement? json = null;
            try
            {
                if (text.Length > 0)
                    json = JsonSerializer.Deserialize<JsonElement>(text);
            }
            catch (JsonException)
            {
            }

            var shownResponse = new Dictionary<string, object?>();
            var headers = new Dictionary<string, string>();
            foreach (var name in fromBrowser ? BrowserResponseHeadersShown : HeadersShown)
                if (response.Headers.TryGetValues(name, out var values))
                    headers[name] = string.Join(", ", values);
            if (headers.Count > 0)
                shownResponse["headers"] = headers;
            shownResponse["body"] = json is { } j ? j : text.Length > 2000 ? text[..2000] + "..." : text;

            var location = response.Headers.Location?.OriginalString;
            var answer = new Answer((int)response.StatusCode, json, location, json == null ? text : null);
            // A browser has no decoded token: it never holds one, the server keeps them. The thief may show the stolen one.
            var jwt = from == "browser" ? null : Decode(bearer) ?? Decode(answer.Text("access_token"));
            Calls.Add(new Call(from, to, request.Method.Method, uri.PathAndQuery, answer.Status,
                shownRequest, shownResponse, jwt));
            return answer;
        }
    }

    /// The form as the page may show it: password and client secret values replaced, whatever their spelling.
    public static Dictionary<string, string> Shown(IReadOnlyDictionary<string, string> form) =>
        form.ToDictionary(kv => kv.Key, kv => IsSecret(kv.Key) ? Hidden : kv.Value);

    private static bool IsSecret(string key) =>
        SecretKeys.Contains(key.ToLowerInvariant().Replace("_", "").Replace("-", ""));

    /// The payload of a JWT (its middle part, base64url JSON), or null if it is not one. The signature is not
    /// checked: this is for showing, not for trusting.
    public static JsonElement? Decode(string? token)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 3 })
            return null;
        try
        {
            var payload = JsonSerializer.Deserialize<JsonElement>(Base64Url(parts[1]));
            return payload.ValueKind == JsonValueKind.Object ? payload : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    public static byte[] Base64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    public static string ToBase64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
