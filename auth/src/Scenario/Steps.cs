using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Lab.Scenario;

/// What a step answers the page: what happened, every call in order, the trace and the code that decided it.
public sealed record StepResult(string Said, IReadOnlyList<Call> Calls,
    [property: JsonPropertyName("trace_id")] string TraceId, IReadOnlyList<string> Code);

/// Passwords and client secrets, from the environment (compose.yaml passes each by name from auth/.env).
/// BffSecret is payments-bff's client secret: the thief has it because it stole the BFF's whole store.
public sealed record Secrets(IReadOnlyDictionary<string, string> Passwords, string AdminSecret, string ServiceSecret,
    string PostgresPassword, string BffSecret)
{
    public static Secrets FromEnvironment()
    {
        static string Need(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException($"{name} is not set (run make-env.sh)");
        return new Secrets(
            new Dictionary<string, string>
            {
                ["sam"] = Need("SAM_PASSWORD"), ["priya"] = Need("PRIYA_PASSWORD"), ["ana"] = Need("ANA_PASSWORD"),
            },
            Need("SCENARIO_ADMIN_SECRET"), Need("APPROVALS_SVC_SECRET"), Need("POSTGRES_PASSWORD"), Need("BFF_SECRET"));
    }
}

/// The browser's and the thief's clients and cookie jars (Program.cs: no automatic redirects, a jar each).
public sealed record BrowserClients(HttpClient BrowserHttp, CookieContainer BrowserJar, HttpClient ThiefHttp,
    CookieContainer ThiefJar);

/// A user's tokens, kept between steps. Expires is the access token's exp.
public sealed record Held(string Access, string Refresh, DateTimeOffset Expires)
{
    public JsonElement Claims => Recorder.Decode(Access)!.Value;
    public bool InGroup(string group) =>
        Claims.TryGetProperty("groups", out var g) && g.EnumerateArray().Any(x => x.GetString() == group);
    public string Groups => Claims.TryGetProperty("groups", out var g)
        ? string.Join(", ", g.EnumerateArray().Select(x => x.GetString()))
        : "";
}

public sealed class StepFailed(string why) : Exception(why);

/// The scenario plays the client for each step on the lab page. It holds the users' tokens between steps, as a front
/// end would, and the payment Sam made. One step runs at a time.
public sealed class Steps(HttpClient http, BrowserClients browsers, Secrets secrets, TimeProvider clock,
    ILogger<Steps> log)
{
    public static readonly ActivitySource Source = new("scenario");

    public const string Keycloak = "http://keycloak:8080";
    public const string Gateway = "http://gateway:8080";
    public const string Ledger = "http://ledger:8080"; // no host port, no gateway route: only the scenario reaches it
    public const string Payments = "http://payments:8080";
    public const string ApprovalsUrl = "http://approvals:8080";
    private const string TokenUrl = Keycloak + "/realms/lab/protocol/openid-connect/token";
    private const string Admin = Keycloak + "/admin/realms/lab";
    public const string Priya = "decc30ae-6eb3-46ae-8d1b-6ab42315fd8a";

    // Approvals keeps each user's groups for 30 s (CurrentGroups.CacheFor). One second more and it must ask again.
    public static readonly TimeSpan PastTheCache = TimeSpan.FromSeconds(31);
    // payments-web-short tokens last 2 s and the services allow 5 s of clock skew: after 8 s it is expired for sure.
    public static readonly TimeSpan PastTheShortToken = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<string, Held> _tokens = [];
    private Guid? _payment;                 // Sam's 5,000 payment, while nobody has approved it
    private DateTimeOffset? _priyaRefusedAt; // when Approvals last learned (and kept) that Priya is not an approver
    private DateTimeOffset? _bffUsed;        // when the browser's BFF session last worked; null: it has none
    private string? _usedRefresh;            // a refresh token the BFF has already swapped (bff-refresh), for the thief

    // Keycloak ends a session idle for 30 min (the realm's SSO idle default), and the BFF's session with it.
    private static readonly TimeSpan BffIdle = TimeSpan.FromMinutes(25);
    private const string Bff = Browser.BffUrl;

    public DateTimeOffset? LastStep { get; private set; }

    public static readonly string[] Ids =
    [
        "sign-in", "junk-at-the-door", "sam-creates", "sam-approves-own", "priya-over-limit", "ana-other-company",
        "priya-approves", "ledger-direct", "remove-priya",
        "bff-sign-in", "bff-refresh", "refresh-reuse", "bff-approves", "bff-sign-out",
        "reset",
    ];

    public async Task<StepResult> Run(string id)
    {
        await _one.WaitAsync();
        try
        {
            LastStep = clock.GetUtcNow();
            using var activity = Source.StartActivity($"step {id}");
            var rec = new Recorder(http);
            string said;
            try
            {
                said = await Do(id, rec);
            }
            catch (Exception e)
            {
                said = $"The step stopped: {e.Message}";
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            }
            log.LogInformation("Step {Step}: {Said}", id, said);
            return new StepResult(said, rec.Calls, activity?.TraceId.ToHexString() ?? "", Links.For(id));
        }
        finally
        {
            _one.Release();
        }
    }

    private Task<string> Do(string id, Recorder rec) => id switch
    {
        "sign-in" => SignInStep(rec),
        "junk-at-the-door" => JunkAtTheDoor(rec),
        "sam-creates" => SamCreates(rec),
        "sam-approves-own" => SamApprovesOwn(rec),
        "priya-over-limit" => PriyaOverLimit(rec),
        "ana-other-company" => AnaOtherCompany(rec),
        "priya-approves" => PriyaApproves(rec),
        "ledger-direct" => LedgerDirect(rec),
        "remove-priya" => RemovePriya(rec),
        "bff-sign-in" => BffSignIn(rec),
        "bff-refresh" => BffRefresh(rec),
        "refresh-reuse" => RefreshReuse(rec),
        "bff-approves" => BffApproves(rec),
        "bff-sign-out" => BffSignOut(rec),
        "reset" => Reset(rec),
        _ => throw new StepFailed($"no step {id}"),
    };

    // -- the steps, in the page's order

    private async Task<string> SignInStep(Recorder rec)
    {
        var priya = await SignIn(rec, "priya");
        var sam = await SignIn(rec, "sam");
        var life = (int)(priya.Expires - clock.GetUtcNow()).TotalSeconds;
        // What the tokens hold, read from them: is there anything about limits or payments?
        var about = new[] { priya, sam }.SelectMany(t => t.Claims.EnumerateObject().Select(c => c.Name))
            .Where(n => n.Contains("limit") || n.Contains("amount") || n.Contains("payment")).Distinct().ToList();
        return $"Priya and Sam signed in (password grant on payments-web). Priya's token says org " +
               $"{priya.Claims.GetProperty("org")} and groups [{priya.Groups}]; Sam's says groups [{sam.Groups}]. " +
               (about.Count == 0
                   ? "No claim in either is about a limit or a payment. "
                   : $"Claims about limits or payments: {string.Join(", ", about)}. ") +
               $"Each lasts {life} s.";
    }

    private async Task<string> JunkAtTheDoor(Recorder rec)
    {
        var priya = await TokenFor(rec, "priya");
        var shortOne = await SignIn(rec, "priya", "payments-web-short", keep: false);
        var shortAt = clock.GetUtcNow();
        var service = await ServiceToken(rec, "approvals-svc", secrets.ServiceSecret);

        var statuses = new List<int>
        {
            (await CreatePayment(rec, null, 5000)).Status,                  // 1. no token
            (await CreatePayment(rec, Tampered(priya.Access), 5000)).Status, // 2. org changed, old signature
        };
        var wait = shortAt + PastTheShortToken - clock.GetUtcNow();
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, clock);
        var age = (clock.GetUtcNow() - shortAt).TotalSeconds;
        statuses.Add((await CreatePayment(rec, shortOne.Access, 5000)).Status); // 3. expired
        statuses.Add((await CreatePayment(rec, service, 5000)).Status);         // 4. audience ledger

        var tried = $"no token; Priya's token with org changed to globex and the old signature; a payments-web-short " +
                    $"token used {age:0.0} s after it arrived (2 s life, 5 s clock skew allowed); an approvals-svc " +
                    "token (audience ledger)";
        if (statuses.All(s => s == 401))
            return $"The gateway answered 401 to all four: {tried}. Its log says why for each. None got past the " +
                   "gateway, so Payments was not called (the trace has no payments span).";
        return $"Expected four 401s; got {string.Join(", ", statuses)} for: {tried}. A status other than 401 " +
               "means the gateway let that token through: see the gateway log and the trace.";
    }

    private async Task<string> SamCreates(Recorder rec)
    {
        var sam = await TokenFor(rec, "sam");
        var created = await CreatePayment(rec, sam.Access, 5000);
        Expect(created, 201);
        _payment = Guid.Parse(created.Text("id"));
        return $"Sam created a payment of 5,000 GBP ({_payment}). Payments took the company " +
               $"({created.Text("org")}) and createdBy ({created.Text("createdBy")}, Sam's sub) from his token, " +
               "not from the body.";
    }

    private async Task<string> SamApprovesOwn(Recorder rec)
    {
        var sam = await TokenFor(rec, "sam");
        var id = await SamsPayment(rec);
        var answer = await Approve(rec, sam.Access, id);
        if (answer.Status == 401)
            return "The gateway refused Sam's token (401), so Approvals never saw the request.";
        return $"The gateway let Sam's valid token through. {Approvals(answer)} His token has groups " +
               $"[{sam.Groups}], and he made the payment.";
    }

    private async Task<string> PriyaOverLimit(Recorder rec)
    {
        var sam = await TokenFor(rec, "sam");
        var big = await CreatePayment(rec, sam.Access, 50000);
        Expect(big, 201);
        var priya = await TokenFor(rec, "priya");
        var answer = await Approve(rec, priya.Access, Guid.Parse(big.Text("id")));
        return $"Sam created a 50,000 payment and Priya approved it. {Approvals(answer)} Her limit is in " +
               "Approvals' own table (approvals.limits), not in her token.";
    }

    private async Task<string> AnaOtherCompany(Recorder rec)
    {
        var ana = await TokenFor(rec, "ana");
        var id = await SamsPayment(rec);
        var answer = await Approve(rec, ana.Access, id);
        return $"Ana's token says org {ana.Claims.GetProperty("org")} and groups [{ana.Groups}]; the payment is " +
               $"acme's. {Approvals(answer)}";
    }

    private async Task<string> PriyaApproves(Recorder rec)
    {
        var priya = await TokenFor(rec, "priya");
        var id = await SamsPayment(rec);
        var answer = await Approve(rec, priya.Access, id);
        if (answer.Status != 200)
            return Approvals(answer);
        _payment = null; // approved: the next step that needs one makes a new one
        return "Priya approved Sam's 5,000 payment. Approvals then wrote to the Ledger with its own token " +
               "(client approvals-svc, audience ledger), not hers, and her id as onBehalfOf. The scenario never " +
               "sees that token: its decoded claims are in the approvals log line \"Service token claims sent to " +
               "the ledger\".";
    }

    private async Task<string> LedgerDirect(Recorder rec)
    {
        var priya = await TokenFor(rec, "priya");
        var answer = await rec.Json(HttpMethod.Post, $"{Ledger}/entries", priya.Access,
            new { paymentId = _payment ?? Guid.NewGuid(), amount = 5000, onBehalfOf = Priya });
        const string only = "Only the scenario can call the Ledger: it has no port on the host and the gateway " +
                            "has no route to it.";
        return answer.Status switch
        {
            401 => $"The Ledger answered 401 to Priya's token: it is for payments-api, not ledger (the ledger log " +
                   $"says why). Even a ledger token must also come from approvals-svc (azp). {only}",
            403 => $"The Ledger answered 403: the token was accepted but azp is {answer.Text("azp")}, not " +
                   $"approvals-svc. {only}",
            201 => $"The Ledger accepted Priya's token and wrote an entry (201). It should not have: check its " +
                   $"audience and azp checks. {only}",
            _ => $"The Ledger answered {answer.Status}. {only}",
        };
    }

    private async Task<string> RemovePriya(Recorder rec)
    {
        var admin = await ServiceToken(rec, "scenario-admin", secrets.AdminSecret);
        var group = await ApproverGroup(rec, admin);
        var back = await PutPriyaBack(rec, admin, group);

        // Her "old" token: one from before the removal, with enough life left to outlast the wait.
        var old = _tokens.GetValueOrDefault("priya");
        if (back || old is null || !old.InGroup("approver") || old.Expires - clock.GetUtcNow() < TimeSpan.FromSeconds(50))
            old = await SignIn(rec, "priya");

        Expect(await rec.Json(HttpMethod.Delete, $"{Admin}/users/{Priya}/groups/{group}", admin), 204);
        var whoami = await rec.Json(HttpMethod.Get, $"{Gateway}/whoami", old.Access);

        // Approvals may hold "approver: yes" for her from before the removal. Wait until it must ask again.
        await Task.Delay(PastTheCache, clock);
        var sam = await TokenFor(rec, "sam");
        var fresh = await CreatePayment(rec, sam.Access, 5000);
        Expect(fresh, 201);
        var left = (int)(old.Expires - clock.GetUtcNow()).TotalSeconds;
        var answer = await Approve(rec, old.Access, Guid.Parse(fresh.Text("id")));
        _priyaRefusedAt = clock.GetUtcNow();

        var renewed = await Refresh(rec, "priya", old);
        var perToken = whoami.Status == 200 && whoami.Text("approverPerToken") == "true";
        return $"Keycloak took Priya out of approver{(back ? " (she was put back first)" : "")}. " +
               (perToken
                   ? "Her old token still says approver: /whoami answered 200, approverPerToken true. "
                   : $"/whoami with her old token answered {whoami.Status}, approverPerToken " +
                     $"{whoami.Text("approverPerToken")}. ") +
               $"The scenario waited {PastTheCache.TotalSeconds:0} s so Approvals' 30 s cache of her groups could " +
               $"not answer from before the removal. With her old token, {left} s still left on it: " +
               $"{Approvals(answer)} A refresh gave her a new token, groups [{renewed.Groups}]: " +
               (renewed.InGroup("approver") ? "approver is still there." : "approver is gone.");
    }

    // -- Priya in a browser, through the BFF. The browser holds a cookie, never a token.

    private async Task<string> BffSignIn(Recorder rec)
    {
        var (browser, _) = People(rec);
        var seen = await BffLogin(rec, browser);
        var asked = QueryHelpers.ParseQuery(new Uri(seen.ToKeycloak.Location!).Query);
        var back = QueryHelpers.ParseQuery(new Uri(seen.Back.Location!).Query);
        var whoami = await browser.Api(HttpMethod.Get, "/whoami");
        Used(whoami);
        var noCsrf = await browser.Api(HttpMethod.Get, "/whoami", csrf: false);
        return $"GET /login: {seen.ToKeycloak.Status} to Keycloak, the URL carrying " +
               $"code_challenge_method {asked.GetValueOrDefault("code_challenge_method")}, " +
               $"{(asked.ContainsKey("code_challenge") ? "a" : "no")} code_challenge, " +
               $"{(asked.ContainsKey("state") ? "a" : "no")} state and {(asked.ContainsKey("nonce") ? "a" : "no")} nonce, " +
               (seen.PreLogin == ""
                   ? "and no pre-login cookie. "
                   : $"and Set-Cookie lab-login ({Attributes(seen.PreLogin)}), " +
                     (seen.PreLoginSent ? "sent back with the state on the callback. " : "not sent on the callback. ")) +
               (seen.FormShown
                   ? $"Keycloak showed its login form (200); posting it as Priya: {seen.Back.Status} "
                   : $"Keycloak skipped its login form (it still had a session for her): {seen.Back.Status} ") +
               $"to the BFF's callback, the URL carrying {string.Join(", ", back.Keys)}. The callback: " +
               $"{seen.Callback.Status}, Set-Cookie lab-session with {Attributes(seen.SetCookie)}. " +
               $"/api/whoami with the cookie and X-CSRF: {whoami.Status}" +
               (whoami.Status == 200
                   ? $"; the token the BFF sent on says sub {Claim(whoami, "sub")}, azp {Claim(whoami, "azp")}, aud " +
                     $"[{Claim(whoami, "aud")}], org {Claim(whoami, "org")}, groups [{Claim(whoami, "groups")}]"
                   : "") +
               $". The same call without X-CSRF: {noCsrf.Status}.";
    }

    private async Task<string> BffRefresh(Recorder rec)
    {
        var (browser, thief) = People(rec);
        await BffSession(rec, browser);
        thief.StealCookie(browser);
        var before = await thief.Get($"{Bff}/lab/session-tokens");
        Expect(before, 200, "the thief could not read the session's tokens");
        Expect(await browser.Post($"{Bff}/lab/expire-access"), 200, "the lab could not expire the access token");
        var call = await browser.Api(HttpMethod.Get, "/whoami");
        Used(call);
        var after = await thief.Get($"{Bff}/lab/session-tokens");
        string r1 = before.Text("refresh"), r2 = after.Text("refresh");
        if (after.Status == 200 && r1 != r2)
            _usedRefresh = r1;
        return $"The thief's copy of the session: refresh token {Short(r1)}. The lab marked the access token " +
               $"expired, and Priya's next call through the BFF (/api/whoami) answered {call.Status}. " +
               (after.Status != 200
                   ? $"The thief's second read: {after.Status}, the BFF no longer has the session."
                   : $"The thief's copy after: refresh token {Short(r2)}, " +
                     (r1 == r2 ? "the same one: nothing rotated" : "a new one in place of the old") +
                     $"; access token {(before.Text("access") == after.Text("access") ? "the same" : "a new one")}.");
    }

    private async Task<string> RefreshReuse(Recorder rec)
    {
        var (browser, thief) = People(rec);
        var ran = "";
        if (_usedRefresh is null)
        {
            await BffRefresh(rec);
            ran = "(bff-refresh ran first, to have one.) ";
        }
        var used = _usedRefresh ?? throw new StepFailed("bff-refresh left no used refresh token");
        _usedRefresh = null;

        // The thief stole the BFF's store, its client secret included, so it can speak to Keycloak as payments-bff.
        var replay = await thief.PostForm(TokenUrl, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "payments-bff",
            ["client_secret"] = secrets.BffSecret,
            ["refresh_token"] = used,
        });
        var expired = await browser.Post($"{Bff}/lab/expire-access");
        var call = await browser.Api(HttpMethod.Get, "/whoami");
        Used(call);
        // Does Keycloak still know her? A new sign-in at the BFF shows it: the login form, or straight back.
        var login = await browser.Get($"{Bff}/login");
        var keycloak = await browser.Follow(login);

        return ran +
               $"The thief sent the refresh token the BFF had already swapped ({Short(used)}) to Keycloak's token " +
               $"endpoint as payments-bff: {Refused(replay)}. Then the lab marked Priya's access token expired " +
               $"({expired.Status}), so her next call made the BFF refresh with its newest refresh token: " +
               $"/api/whoami answered {call.Status}" +
               (call.Status == 401 ? " (the BFF no longer has a session for her; its log line says what Keycloak answered)" : "") +
               $". A new sign-in at the BFF: {AtKeycloak(keycloak)}.";
    }

    private async Task<string> BffApproves(Recorder rec)
    {
        var (browser, _) = People(rec);
        var admin = await ServiceToken(rec, "scenario-admin", secrets.AdminSecret);
        var back = await PutPriyaBack(rec, admin, await ApproverGroup(rec, admin));
        await BffSession(rec, browser);
        // A session from before she was put back holds a token without approver: expire it, so the BFF refreshes.
        if (back)
            Expect(await browser.Post($"{Bff}/lab/expire-access"), 200, "the lab could not expire the access token");
        var waited = await WaitOutRefusal();
        var id = await SamsPayment(rec);
        var answer = await browser.Api(HttpMethod.Post, $"/payments/{id}/approve");
        Used(answer);
        var first = (back ? "Priya was put back in approver first. " : "") +
                    (waited > 0 ? $"The scenario waited {waited} s for Approvals' cache of her groups. " : "");
        if (answer.Status != 200)
            return first + $"Priya's approve through the BFF answered {answer.Status}" +
                   (answer.Text("reason") is { Length: > 0 } why ? $": {why}." : ".");
        _payment = null;
        var entry = answer.Json!.Value.GetProperty("ledgerEntry");
        string Field(string name) => entry.TryGetProperty(name, out var v) ? v.ToString() : "(none)";
        return first + $"Priya approved Sam's 5,000 payment through the BFF ({answer.Status}). The ledger entry " +
               $"says vouchedBy {Field("vouchedBy")}, onBehalfOf {Field("onBehalfOf")}" +
               (Field("onBehalfOf") == Priya ? " (Priya's id)" : "") + $", writtenBy {Field("writtenBy")}. " +
               "The token Approvals sent the ledger is in the approvals log line \"" +
               (Field("vouchedBy") == "keycloak" ? "Exchanged" : "Service") + " token claims sent to the ledger\".";
    }

    private async Task<string> BffSignOut(Recorder rec)
    {
        var (browser, thief) = People(rec);
        await BffSession(rec, browser);
        thief.StealCookie(browser);
        var stolen = await thief.Get($"{Bff}/lab/session-tokens");
        Expect(stolen, 200, "the thief could not read the session's tokens");

        var logout = await browser.Post($"{Bff}/logout");
        Expect(logout, 200, "the BFF did not sign her out");
        _bffUsed = null;
        _usedRefresh = null; // its session is gone: that token would be refused as a dead session, not as a reuse
        var cookieKept = browsers.BrowserJar.GetCookies(new Uri(Bff))[SessionCookie] != null;
        // The browser goes where the BFF said: Keycloak's end-session endpoint, which may send it on.
        var end = await browser.Get(logout.Text("endSession"));
        var then = end.Location != null ? await browser.Follow(end) : null;

        // What is left over: the thief's copies, and Keycloak's memory of her.
        var oldCookie = await thief.Api(HttpMethod.Get, "/whoami");
        var oldRefresh = await thief.PostForm(TokenUrl, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "payments-bff",
            ["client_secret"] = secrets.BffSecret,
            ["refresh_token"] = stolen.Text("refresh"),
        });
        var keycloak = await browser.Follow(await browser.Get($"{Bff}/login"));
        var access = stolen.Text("access");
        var oldAccess = await thief.WithToken($"{Gateway}/whoami", access);
        var exp = Recorder.Decode(access)?.GetProperty("exp").GetInt64() ?? 0;
        var left = (int)(DateTimeOffset.FromUnixTimeSeconds(exp) - clock.GetUtcNow()).TotalSeconds;

        return $"The thief copied the session's tokens first. POST /logout: {logout.Status}, revoked " +
               $"{logout.Text("revoked")}; the browser's jar {(cookieKept ? "still holds" : "no longer holds")} " +
               $"lab-session. Keycloak's end-session URL: {Hop(end)}" +
               (then != null ? $"; following that: {Hop(then)}" : "") + ". Afterwards: " +
               $"the old cookie at /api/whoami: {oldCookie.Status}; the old refresh token at Keycloak: " +
               $"{Refused(oldRefresh)}; a new sign-in at the BFF: {AtKeycloak(keycloak)}; the old access token " +
               $"straight at the gateway (/whoami): {oldAccess.Status}, with {left} s left before its exp.";
    }

    private async Task<string> Reset(Recorder rec)
    {
        _tokens.Clear();
        _payment = null;
        _bffUsed = null;
        _usedRefresh = null;
        await using (var db = new NpgsqlConnection(
                         $"Host=postgres;Database=lab;Username=postgres;Password={secrets.PostgresPassword}"))
        {
            await db.OpenAsync();
            await using var truncate = new NpgsqlCommand(
                "TRUNCATE payments.payments, approvals.approvals, ledger.entries; " +
                "DELETE FROM bff.sessions; DELETE FROM bff.logins", db);
            await truncate.ExecuteNonQueryAsync();
        }
        Forget(browsers.BrowserJar);
        Forget(browsers.ThiefJar);

        var admin = await ServiceToken(rec, "scenario-admin", secrets.AdminSecret);
        var back = await PutPriyaBack(rec, admin, await ApproverGroup(rec, admin));
        // Ends every Keycloak session of hers, so the next bff-sign-in starts at the login form.
        Expect(await rec.Json(HttpMethod.Post, $"{Admin}/users/{Priya}/logout", admin), 204, "could not end her sessions");

        // Approvals may still keep "Priya: not an approver" from remove-priya. Wait that out, so the next
        // priya-approves sees her as she is now.
        var waited = await WaitOutRefusal();
        return "Payments, approvals, the ledger and the BFF's sessions are empty (the limits stay), the scenario " +
               "holds no tokens, the browser and the thief no cookies, Keycloak no session for Priya" +
               (back ? ", and Priya is back in approver" : ", and Priya is in approver") +
               (waited > 0 ? $". It waited {waited} s for Approvals' 30 s cache of her groups to run out." : ".");
    }

    // -- the moves the steps are made of

    private async Task<Held> SignIn(Recorder rec, string user, string client = "payments-web", bool keep = true)
    {
        var answer = await rec.Form(TokenUrl, new()
        {
            ["grant_type"] = "password",
            ["client_id"] = client,
            ["username"] = user,
            ["password"] = secrets.Passwords[user],
        });
        var held = Holding(answer, $"{user} could not sign in");
        if (keep)
            _tokens[user] = held;
        return held;
    }

    private async Task<Held> Refresh(Recorder rec, string user, Held old)
    {
        var answer = await rec.Form(TokenUrl, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "payments-web",
            ["refresh_token"] = old.Refresh,
        });
        return _tokens[user] = Holding(answer, $"{user}'s refresh was refused");
    }

    private Held Holding(Answer answer, string why)
    {
        Expect(answer, 200, why);
        var access = answer.Text("access_token");
        var exp = Recorder.Decode(access)?.GetProperty("exp").GetInt64() ?? throw new StepFailed($"{why}: no token");
        return new Held(access, answer.Text("refresh_token"), DateTimeOffset.FromUnixTimeSeconds(exp));
    }

    /// The user's kept token, or a new sign-in if there is none or it has less than 30 s left.
    private async Task<Held> TokenFor(Recorder rec, string user) =>
        _tokens.TryGetValue(user, out var held) && held.Expires - clock.GetUtcNow() > TimeSpan.FromSeconds(30)
            ? held
            : await SignIn(rec, user);

    private static async Task<string> ServiceToken(Recorder rec, string client, string secret)
    {
        var answer = await rec.Form(TokenUrl, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = client,
            ["client_secret"] = secret,
        });
        Expect(answer, 200, $"{client} could not get a token");
        return answer.Text("access_token");
    }

    private static Task<Answer> CreatePayment(Recorder rec, string? token, int amount) =>
        rec.Json(HttpMethod.Post, $"{Gateway}/payments", token, new { amount, currency = "GBP" });

    private static Task<Answer> Approve(Recorder rec, string token, Guid payment) =>
        rec.Json(HttpMethod.Post, $"{Gateway}/payments/{payment}/approve", token);

    /// What came back from an approve, as it happened: the gateway's 401, or Approvals' answer and reason.
    private static string Approvals(Answer answer) => answer.Status switch
    {
        401 => "The gateway refused the token (401): Approvals never saw it.",
        200 => $"Approvals allowed it (200): {answer.Text("reason")}.",
        _ => $"Approvals answered {answer.Status}: {answer.Text("reason")}.",
    };

    /// Sam's unapproved 5,000 payment; if there is none yet, Sam makes one.
    private async Task<Guid> SamsPayment(Recorder rec)
    {
        if (_payment is { } id)
            return id;
        var sam = await TokenFor(rec, "sam");
        var created = await CreatePayment(rec, sam.Access, 5000);
        Expect(created, 201, "Sam could not create a payment");
        return (_payment = Guid.Parse(created.Text("id"))).Value;
    }

    private static async Task<string> ApproverGroup(Recorder rec, string admin)
    {
        var answer = await rec.Json(HttpMethod.Get, $"{Admin}/groups?search=approver&exact=true", admin);
        Expect(answer, 200, "could not read the groups");
        return answer.Json!.Value.EnumerateArray().First(g => g.GetProperty("name").GetString() == "approver")
            .GetProperty("id").GetString()!;
    }

    /// Puts Priya back in approver if she is not in it. True if she had to be.
    private static async Task<bool> PutPriyaBack(Recorder rec, string admin, string group)
    {
        var now = await rec.Json(HttpMethod.Get, $"{Admin}/users/{Priya}/groups", admin);
        Expect(now, 200, "could not read Priya's groups");
        if (now.Json!.Value.EnumerateArray().Any(g => g.GetProperty("id").GetString() == group))
            return false;
        Expect(await rec.Json(HttpMethod.Put, $"{Admin}/users/{Priya}/groups/{group}", admin), 204);
        return true;
    }

    /// The token with one claim changed (org: globex) and the signature left as it was.
    private static string Tampered(string token)
    {
        var parts = token.Split('.');
        var payload = JsonNode.Parse(Recorder.Base64Url(parts[1]))!.AsObject();
        payload["org"] = "globex";
        return $"{parts[0]}.{Recorder.ToBase64Url(payload.ToJsonString())}.{parts[2]}";
    }

    /// Waits until Approvals can no longer answer "Priya: not an approver" from its cache. The seconds it waited.
    private async Task<int> WaitOutRefusal()
    {
        var waited = 0;
        if (_priyaRefusedAt is { } at && at + PastTheCache - clock.GetUtcNow() is { } rest && rest > TimeSpan.Zero)
        {
            waited = (int)Math.Ceiling(rest.TotalSeconds);
            await Task.Delay(rest, clock);
        }
        _priyaRefusedAt = null;
        return waited;
    }

    // -- the browser's moves

    private const string SessionCookie = "lab-session";

    private (Browser Browser, Browser Thief) People(Recorder rec) =>
        (new Browser(rec, browsers.BrowserHttp, browsers.BrowserJar),
            new Browser(rec, browsers.ThiefHttp, browsers.ThiefJar, from: "thief"));

    private sealed record LoginSeen(Answer ToKeycloak, string PreLogin, bool FormShown, Answer Back, bool PreLoginSent,
        Answer Callback, string SetCookie);

    /// Priya signs in at the BFF as a browser does: the BFF's /login, Keycloak's form (unless Keycloak still has a
    /// session for her, F3), back to the BFF's callback, which sets the session cookie.
    private async Task<LoginSeen> BffLogin(Recorder rec, Browser browser)
    {
        var login = await browser.Get($"{Bff}/login");
        Expect(login, 302, "the BFF did not send the browser to Keycloak");
        var preLogin = SetCookieFor(LastHeader(rec, "Set-Cookie"), "lab-login");
        var page = await browser.Follow(login);
        var back = page;
        if (page.Status == 200)
        {
            var (action, fields) = Browser.LoginForm(page.Html ?? "");
            fields["username"] = "priya";
            fields["password"] = secrets.Passwords["priya"];
            back = await browser.PostForm(action, fields);
        }
        if (back.Status != 302 || back.Location?.StartsWith($"{Bff}/callback") != true)
            throw new StepFailed($"Keycloak did not send the browser back to the BFF: {back.Status} {back.Location}");
        var callback = await browser.Follow(back);
        var state = QueryHelpers.ParseQuery(new Uri(back.Location).Query).GetValueOrDefault("state").ToString();
        var preLoginSent = LastRequestHeader(rec, "Cookie").Split("; ").Contains($"lab-login={state}");
        Expect(callback, 302, "the BFF's callback refused");
        _bffUsed = clock.GetUtcNow();
        return new LoginSeen(login, preLogin, page.Status == 200, back, preLoginSent, callback,
            SetCookieFor(LastHeader(rec, "Set-Cookie"), "lab-session"));
    }

    /// The browser's BFF session: the one it has, or a new sign-in if it has none or it has been idle too long.
    private async Task BffSession(Recorder rec, Browser browser)
    {
        if (_bffUsed is not { } used || clock.GetUtcNow() - used > BffIdle
            || browsers.BrowserJar.GetCookies(new Uri(Bff))[SessionCookie] == null)
            await BffLogin(rec, browser);
    }

    /// After a browser call through the BFF: a 401 means the BFF has no session for it any more.
    private void Used(Answer answer) => _bffUsed = answer.Status == 401 ? null : clock.GetUtcNow();

    /// Empties a cookie jar. CookieContainer has no Clear: each cookie is marked expired, and the jar drops it.
    public static void Forget(CookieContainer jar)
    {
        foreach (Cookie cookie in jar.GetAllCookies())
            cookie.Expired = true;
    }

    /// A response header of the step's last call, as the page shows it.
    private static string LastHeader(Recorder rec, string name) =>
        rec.Calls[^1].Response.GetValueOrDefault("headers") is Dictionary<string, string> h
        && h.TryGetValue(name, out var v) ? v : "";

    private static string LastRequestHeader(Recorder rec, string name) =>
        rec.Calls[^1].Request.GetValueOrDefault("headers") is Dictionary<string, string> h
        && h.TryGetValue(name, out var v) ? v : "";

    /// One cookie's Set-Cookie out of a recorded header that may hold several, joined with ", " (an expires date has a
    /// comma too, so split only where a name= follows); "" if it is not there.
    private static string SetCookieFor(string header, string name) =>
        Regex.Split(header, ", (?=[^;=, ]+=)").FirstOrDefault(c => c.StartsWith(name + "=")) ?? "";

    /// A Set-Cookie's attributes, without the value: "path=/; samesite=strict; httponly".
    private static string Attributes(string setCookie) =>
        string.Join("; ", setCookie.Split(';').Skip(1).Select(a => a.Trim()));

    /// A claim from /whoami's answer (the token as Approvals saw it); arrays joined; "" if the token has none.
    private static string Claim(Answer answer, string name) =>
        answer.Json is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty("claims", out var c)
        && c.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray().Select(x => x.GetString())) : v.ToString()
            : "";

    /// A token named without showing it: its jti (Keycloak's refresh tokens are JWTs), else its last 6 characters.
    private static string Short(string token) =>
        Recorder.Decode(token) is { } claims && claims.TryGetProperty("jti", out var jti)
            ? $"jti ...{jti.GetString()![^Math.Min(8, jti.GetString()!.Length)..]}"
            : token.Length > 6 ? $"...{token[^6..]}" : "(none)";

    /// Keycloak's answer at the token endpoint, as it gave it.
    private static string Refused(Answer answer) => answer.Status == 200
        ? "200, with new tokens"
        : $"{answer.Status} {answer.Text("error")}, \"{answer.Text("error_description")}\"";

    /// Where a sign-in at the BFF ended up at Keycloak.
    private static string AtKeycloak(Answer answer) =>
        answer.Status == 200 && answer.Html?.Contains("kc-form-login") == true
            ? "Keycloak showed its login form (200)"
            : answer.Status == 302 && answer.Location?.StartsWith($"{Bff}/callback") == true
                ? "Keycloak sent the browser straight back to the BFF's callback with a code (302): it still had a " +
                  "session for her"
                : $"Keycloak answered {answer.Status}";

    /// A status, and where it redirects to (without the query).
    private static string Hop(Answer answer) =>
        answer.Location is { } to ? $"{answer.Status} to {to.Split('?')[0]}" : $"{answer.Status}";

    private static void Expect(Answer answer, int status, string? why = null)
    {
        if (answer.Status != status)
            throw new StepFailed($"{why ?? "unexpected answer"}: {answer.Status}, not {status}");
    }
}
