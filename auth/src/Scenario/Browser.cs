using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lab.Scenario;

/// A browser for the scenario to play: it keeps cookies in its own jar, never follows a redirect by itself (the page
/// shows each hop), and sends every call through the Recorder. The thief is a second Browser, from "thief", holding
/// a copy of the victim's session cookie.
public sealed partial class Browser(Recorder rec, HttpClient http, CookieContainer jar, string from = "browser")
{
    public const string BffUrl = "http://bff:8080";
    private CookieContainer Jar => jar;
    private Uri? _last; // the page the last call went to: a redirect's Location may be relative to it

    public Task<Answer> Get(string url) => Send(new HttpRequestMessage(HttpMethod.Get, url), null);

    /// A form post, as the login page does. Passwords are sent but shown as "(hidden)".
    public Task<Answer> PostForm(string url, Dictionary<string, string> form) =>
        Send(new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) },
            Recorder.Shown(form));

    /// A call to the BFF's API. `path` is what follows /api, such as "/payments". The page's script sends X-CSRF: 1
    /// on every call (csrf false leaves it off, to show the BFF refusing a call that lacks it).
    public Task<Answer> Api(HttpMethod method, string path, object? body = null, bool csrf = true)
    {
        var request = new HttpRequestMessage(method, $"{BffUrl}/api{path}");
        if (csrf)
            request.Headers.TryAddWithoutValidation("X-CSRF", "1");
        if (body != null)
            request.Content = JsonContent.Create(body);
        return Send(request, body == null ? null : JsonSerializer.SerializeToElement(body));
    }

    /// A POST with no body (the BFF's /logout, the lab's /lab/expire-access), with X-CSRF as the page's script sends it.
    public Task<Answer> Post(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("X-CSRF", "1");
        return Send(request, null);
    }

    /// A call with a token as Bearer: what a thief can do with a stolen access token, without the BFF.
    public Task<Answer> WithToken(string url, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return Send(request, null);
    }

    /// One redirect hop: GET where the answer's Location points. A browser does this by itself; here each hop is a
    /// step the page can show.
    public Task<Answer> Follow(Answer answer)
    {
        var location = answer.Location ?? throw new StepFailed($"No redirect to follow (status {answer.Status})");
        return Get(new Uri(_last ?? throw new StepFailed("Nothing to follow from: the browser has made no call yet"), location).ToString());
    }

    /// The thief's copy of the victim's session cookie: what malware or a leaked log would give.
    public void StealCookie(Browser victim)
    {
        var stolen = victim.Jar.GetCookies(new Uri(BffUrl))["lab-session"]
            ?? throw new StepFailed("The victim has no lab-session cookie to steal");
        jar.Add(new Uri(BffUrl), new Cookie(stolen.Name, stolen.Value));
    }

    /// Keycloak's login form: where it posts to and its hidden inputs. The caller adds username and password.
    public static (string Action, Dictionary<string, string> Fields) LoginForm(string html)
    {
        var form = FormTag().Match(html);
        if (!form.Success)
            throw new StepFailed("No login form (kc-form-login) in the page");
        var action = WebUtility.HtmlDecode(Attribute(form.Value, "action"));
        var fields = new Dictionary<string, string>();
        foreach (Match input in HiddenInput().Matches(html))
            fields[WebUtility.HtmlDecode(Attribute(input.Value, "name"))] =
                WebUtility.HtmlDecode(Attribute(input.Value, "value", required: false));
        return (action, fields);
    }

    private Task<Answer> Send(HttpRequestMessage request, object? shownBody)
    {
        _last = request.RequestUri;
        // Keycloak marks its cookies Secure on localhost. A browser still sends them there over http, because it trusts
        // localhost; CookieContainer does not know that rule, so apply it here.
        foreach (Cookie cookie in jar.GetAllCookies())
            if (cookie.Domain == "localhost")
                cookie.Secure = false;
        request.Options.Set(Recorder.CookiesSent, jar.GetCookieHeader(request.RequestUri!));
        return rec.Send(from, http, request, shownBody);
    }

    private static string Attribute(string tag, string name, bool required = true)
    {
        var m = Regex.Match(tag, $"""\s{name}="([^"]*)"|\s{name}='([^']*)'""");
        if (m.Success)
            return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return required ? throw new StepFailed($"The login form has no {name}") : "";
    }

    [GeneratedRegex("""<form\b[^>]*\bid="kc-form-login"[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex FormTag();

    [GeneratedRegex("""<input\b[^>]*\btype="hidden"[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInput();
}
