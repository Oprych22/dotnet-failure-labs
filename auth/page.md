A payments API for two companies. Keycloak signs people in, a gateway checks their tokens, and three small services
decide what each may do. Each step makes real calls to that stack.

## What you will see

- What a token carries (who you are, your groups) and leaves out (your limit, your payments).
- Where each refusal is made: at the gateway (a good token for this API?) or in Approvals (may this person approve
  this payment, now?).
- How long a removed role keeps working: a token is a statement made at sign-in, true until it expires.
- How a browser signs in without ever holding a token, and what rotating, reusing and revoking a refresh token do.

## What each part stands for on AWS

| Lab part | Stands for |
|---|---|
| Keycloak realm with users, groups, two clients | Cognito user pool (groups, app client, resource server) |
| Gateway (.NET + YARP) checking JWT signature, `iss`, `aud`, `exp` from cached JWKS | API Gateway JWT authorizer (HTTP APIs), or an ALB `jwt-validation` rule |
| Payments, Approvals, Ledger (.NET minimal APIs) with Postgres | services on ECS/Lambda with Aurora |
| Approvals' service account (client credentials, audience `ledger`) | Cognito machine-to-machine app client, or IAM SigV4 |
| The BFF (.NET + YARP, sessions in Postgres) signing in with `payments-bff` | Cognito managed login with a confidential app client, and a BFF on ECS or Lambda behind the same site as the front end |
| Approvals exchanging Priya's token for one for the Ledger | Cognito token exchange (Essentials and Plus plans) |
| Jaeger | X-Ray / CloudWatch traces |

The realm has seven clients of its own (beside Keycloak's built-in ones): `payments-web` for the users,
`approvals-svc` for the service, `payments-bff` for the BFF (a secret, the code flow only), `ledger` (an audience
for token exchange, nothing signs in with it), and three lab tools (a 2-second copy of `payments-web`,
`approvals-reader`, `scenario-admin`).

Cognito differs in detail: the app client is in `client_id`, `aud` appears only with a resource binding, groups are
`cognito:groups`, and a claim like `org` needs a pre token generation Lambda. A machine-to-machine token has no
`azp` (its `sub` is the client id), so a Cognito Ledger checks `client_id` and a scope. An ALB checks `aud` only if
added as an extra claim.

## The parts, and who trusts whom

- **Keycloak** holds the users, their company (`org`) and groups, and signs every token. Everything else trusts its
  keys.
- **The gateway** accepts a token only if Keycloak signed it, it has not expired, and its audience is `payments-api`.
  It routes to Payments and Approvals, and knows nothing about payments.
- **Payments** checks the token again, and takes the company and the creator from it, never from the request body.
- **Approvals** checks the token again, then applies the rules: its own table of limits, the payment as Payments has
  it, and, last, Keycloak asked now about the caller's groups.
- **The Ledger** accepts only tokens with audience `ledger` that were issued to `approvals-svc`. The gateway has no
  route to it.
- **The BFF** (backend for frontend) is the browser's only door in the later steps. It signs Priya in with
  `payments-bff`, keeps her tokens in its own Postgres schema, and gives the browser a cookie with an opaque id. On each
  API call it swaps the cookie for her access token and sends the call to the gateway.
- **The scenario** plays the front end. It signs the users in, keeps their tokens between steps, and makes each call.
  In the BFF steps it plays a browser (a cookie jar, no tokens) and a thief.

The users: at acme, Sam (creator and approver, with no limit), Priya (approver, limit 10,000) and Lee (approver, limit
1,000,000); at globex, Ana (approver). Access tokens last [five minutes, a realm
setting](code:keycloak/realm-lab.json#L4-L4). That is the longest a removed role works with an old token; shorter means
more refreshes.

## The steps

### Signing in

A token has three parts: a header, the claims, and a signature over both. Anyone can read the claims; only Keycloak
can make a signature the services accept. The claims come from the client's
[mappers](code:keycloak/realm-lab.json#L31-L73): an audience mapper adds `payments-api` to `aud`, one copies the user's
`org`, one lists their groups. Nothing maps a limit or a payment. Those change often, and they belong to the services
that own them.

The scenario signs in with the password grant: it sends the user name and password straight to Keycloak's token
endpoint ([the sign-in](src/Scenario/Steps.cs#L493-L506)). Here it plays no browser.
OAuth 2.1 leaves the password grant out and RFC 9700 says not to use it: the client sees the password. A real
front end sends the user to the identity provider's login page and swaps the one-time code it gets back for tokens:
authorization code with PKCE. On AWS that is Cognito's managed login. The step `bff-sign-in`, further down, runs that
flow through a BFF, every redirect shown. A second way to see it: start the lab and open
[Keycloak's account console](http://localhost:8117/realms/lab/account). It is itself a client that signs in that
way, and the address of its login page shows `response_type=code` and a `code_challenge`. The users' passwords are in
`auth/.env`.

:::step sign-in
Sign in as Priya and as Sam
Watch for: org and groups in each decoded token, Sam in both approver and creator, no limit or payment, and about 300 s of life.
:::

### Junk at the door

The gateway turns away anything that is not a good token for this API, before any service sees it. It checks
[the signature against Keycloak's keys, the issuer, the audience and the expiry](src/Common/Jwt.cs#L16-L27), and
every route [needs a signed-in caller](src/Gateway/Routes.cs#L21-L27). The step tries four: no token; Priya's
token with `org` changed to globex and the old signature ([the tampering](src/Scenario/Steps.cs#L589-L596)); a
token from the [2-second client](code:keycloak/realm-lab.json#L86-L88), used 8 seconds later; and a good token for the
wrong audience, `ledger` (to get it, the scenario holds approvals-svc's secret: a lab shortcut).

Why 8 seconds, not 3: the services allow [5 seconds of clock skew](src/Common/Jwt.cs#L25-L25), as clocks never
agree exactly. The .NET default is 5 minutes, which would add 5 minutes to every token's life. The 401 tells the
caller little, on purpose. The reason goes to the log,
[chosen here](src/Common/Rejections.cs#L21-L28) by code the gateway and the Ledger share: `no token`,
`bad signature`, `expired`, `wrong audience`, or `invalid token (...)` for anything else, such as a token that is not
a JWT at all. The `WWW-Authenticate` header on the wrong-audience 401 says "The audience '(null)' is invalid": the
exception did not carry the audience, so read the log line for the real reason.

:::step junk-at-the-door
Send four bad tokens to the gateway
Watch for: four 401s, a gateway log line with the reason for each, and no payments span in the trace. It takes about 8 s.
:::

### Sam creates a payment

Who made a payment, and for which company, must come from the token, never the body, or anyone could create
payments in another company's name. [Payments takes both from the claims](src/Payments/Program.cs#L17-L36)
and stores Sam's `sub` as `createdBy`. The body says only how much.

:::step sam-creates
Sam creates a payment of 5,000
Watch for: 201, with org acme and createdBy Sam's sub, though the body sent neither.
:::

### Sam approves his own payment

The gateway lets this through: Sam's token is good. Whether he may approve is not a question about the token, so
Approvals answers it, [in one place](src/Approvals/Rules.cs#L25-L27). Sam is in the approver group as well as
creator; in a small company one person often is. That is why four eyes has to be a rule: the roles alone would let
him approve his own payment. The rule compares the payment's `createdBy` with the caller's `sub`.

Approvals [checks what the token and its own data can answer first](src/Approvals/Program.cs#L71-L74), and asks
Keycloak only if all of that passes.

:::step sam-approves-own
Sam approves his own payment
Watch for: the gateway passes it, then Approvals answers 403 "four eyes: you created it".
:::

### Priya and the limit

Sam creates a 50,000 payment; Priya approves it. Her limit, 10,000, is
[in Approvals' own table](src/Approvals/Store.cs#L32-L39), not her token: in a token it would be stale for up to
five minutes, readable by every service, and a business rule owned by the identity provider.
[The check](src/Approvals/Rules.cs#L29-L31) also refuses anyone with no limit row, so Sam can approve nothing.

:::step priya-over-limit
Priya approves a 50,000 payment
Watch for: 403 "over your approval limit", and the decision log line with limit 10000.00.
:::

### Ana at another company

Ana is an approver at globex, with a good token, so the gateway lets her in. Approvals
[reads who she is from the token](src/Approvals/Program.cs#L47-L51) and
[compares her company with the payment's](src/Approvals/Rules.cs#L21-L23). This is the check that keeps tenants
apart, and it has to be made against the row itself: one company's ids must never work for another.

:::step ana-other-company
Ana (globex) approves acme's payment
Watch for: 403 "payment belongs to another company", with org globex in her token and acme on the payment.
:::

### Priya approves

Now [all five rules](src/Approvals/Rules.cs#L15-L38) pass, and Approvals writes to the Ledger. Priya's token is
for `payments-api`, so it
[gets a token of its own](src/Approvals/ClientToken.cs#L18-L40) with client credentials (its client id and
secret, no user), keeps it until 30 seconds before it expires, and
[sends it, naming Priya in the body](src/Approvals/Clients.cs#L44-L57) as `onBehalfOf`. The
[mapper on approvals-svc](code:keycloak/realm-lab.json#L146-L159) puts `ledger` in its audience. The Ledger
[checks who asked for the token](src/Ledger/Program.cs#L17-L27): `azp` must be `approvals-svc`.

The scenario never sees that token; the approvals log line "Service token claims sent to the ledger" shows its
claims: `aud` ledger, `azp` approvals-svc, and no user at all.

:::step priya-approves
Priya approves Sam's 5,000 payment
Watch for: 200 with a ledger entry written by approvals-svc on behalf of Priya, and the service token's claims in the approvals log.
:::

### Straight to the Ledger

Only something inside the lab network can reach the Ledger, so here the scenario plays an insider with Priya's
token. The Ledger
[accepts only audience `ledger`](src/Ledger/Program.cs#L7-L7), so the token is refused before any of its own code
runs. Even a token for `ledger` would also need [`azp` approvals-svc](src/Ledger/Program.cs#L19-L27). The network
is one wall; the token check is the one that holds when the network has a hole.

:::step ledger-direct
Call the Ledger directly with Priya's token
Watch for: 401, and the ledger log line "401 at the ledger: wrong audience".
:::

### Taking a role away

The scenario removes Priya from the approver group through Keycloak's admin API. Her token does not change: it says
approver until it expires.
[/whoami](src/Approvals/Program.cs#L135-L142) believes only the token, and still answers that she is an
approver. Any token-only check stays wrong for the token's life.

Approval moves money, so Approvals does not trust the token on this point. When the token-only checks pass, it [asks
Keycloak for her groups now](src/Approvals/Program.cs#L76-L88); if Keycloak cannot be asked, the answer is no. It
reads them through Keycloak's admin API with a client that may read every user: a lab shortcut. It [keeps each answer
for 30 seconds](src/Approvals/CurrentGroups.cs#L11-L24), so that cache is itself a window in which a removed
approver still gets yes: smaller than the token's five minutes, but there. The step waits 31 seconds after the removal,
so the cache cannot answer from before it; then Sam creates a fresh payment and Priya approves it with her old token.
Last, it [refreshes her token](src/Scenario/Steps.cs#L508-L517): Keycloak builds the new one from her groups as
they are now.

:::step remove-priya
Remove Priya from the approver group
Watch for: /whoami still says approver, the approve is 403 "no longer an approver (checked now)" with time left on her token, and the refreshed token has no approver. It takes about 31 s.
:::

### In a browser, through a BFF

The steps so far sign in with the password grant and hold tokens in the scenario. The next five are the flows of
Priya in a browser, through a backend for frontend (BFF).
The browser holds a cookie and nothing else; the BFF holds her tokens and adds the access token to each API call. On
AWS: Cognito managed login (`/oauth2/authorize`, `/oauth2/token`, `/oauth2/revoke`, `/logout`) with a confidential app
client, and a BFF on ECS or Lambda served from the same site as the front end.

Three things to know before you start:

- **The cookie is not `Secure` and has no `__Host-` prefix.** The lab is plain http, and a browser drops a `Secure`
  cookie there. In production set both: `__Host-` makes the browser refuse the cookie unless it is `Secure`, has
  `Path=/` and names no domain.
- **The thief stands in for a theft.** It reads the session's tokens from a
  [lab-only route](src/Bff/LabRoutes.cs#L9-L13), as if it had stolen the BFF's session store, and it holds the
  BFF's client secret too, so it can speak to Keycloak as `payments-bff`. A real BFF has no such route; it is a lab
  shortcut, like the approvals-svc secret in junk-at-the-door. The point of the steps is what a stolen token is still
  good for, not how it was stolen.
- **Order matters after remove-priya.** Run straight after it, `bff-sign-in` shows `groups []`: she is out of approver
  until `bff-approves` puts her back. That step then waits 31 s for Approvals' cache of her groups.

#### Signing in through the BFF

The browser goes to the BFF's [/login](src/Bff/SignIn.cs#L19-L46), which sends it to Keycloak with a `state`, a
`nonce` and a [PKCE challenge](src/Bff/Pkce.cs#L1-L15): the hash of a secret the BFF keeps. Keycloak shows its
login form; Priya signs in; Keycloak sends the browser back to [the callback](src/Bff/SignIn.cs#L48-L103) with a
one-time code. The BFF checks the `state`, swaps the code for tokens with its secret and the PKCE verifier (a stolen
code is worth nothing without both), checks the ID token's `nonce`, and stores the tokens. The browser gets
[a cookie](src/Bff/SignIn.cs#L98-L101) with an opaque id: `HttpOnly`, so no script can read it, and
`SameSite=Strict`, so another site cannot make the browser send it.

/login also puts the `state` in [a short pre-login cookie](src/Bff/SignIn.cs#L37-L43), `lab-login`, and the
callback [refuses a `state` that does not match it](src/Bff/SignIn.cs#L57-L64). That ties the callback to the
browser that started the sign-in: without it, an attacker could send Priya to the callback with a code from the
attacker's own sign-in, and she would be signed in as the attacker. The session cookie has no `Max-Age`, so it lasts
until the browser closes; the BFF's session row ends with the current refresh token, and moves forward each time the
token rotates; Keycloak's maximum for its own sign-in session is the ceiling.

On each API call the BFF [checks the cookie and an `X-CSRF` header](src/Bff/Api.cs#L42-L81), then
[takes the cookie off and puts the access token on](src/Bff/Api.cs#L170-L178) before the gateway sees the call.
The header is the second guard against cross-site requests: a form or link on another site cannot add it. The token
the BFF sends has `azp` payments-bff and `aud` both payments-api and approvals-svc (the
[client's mappers](code:keycloak/realm-lab.json#L212-L287)); the gateway checks it exactly as before.

Keycloak sets cookies of its own on its own host when the form is posted. One, `KEYCLOAK_IDENTITY`, looks like a JWT:
it is Keycloak's sign-in session, not a token from the BFF. It has no `aud`, so the gateway would refuse it. It is why a
second sign-in can skip the form.

:::step bff-sign-in
Priya signs in through the BFF
Watch for: /login 302 to Keycloak with code_challenge_method S256 and Set-Cookie lab-login, sent back at the callback, the callback's Set-Cookie lab-session with httponly and samesite=strict, /api/whoami 200 with azp payments-bff, and 403 without X-CSRF. Straight after remove-priya, groups [].
:::

#### Refreshing, with rotation

Access tokens last five minutes. When one has less than 30 seconds left, the BFF
[swaps the refresh token for a new pair](src/Bff/Api.cs#L83-L126) before sending the call on. The realm has
[rotation on](code:keycloak/realm-lab.json#L442-L443): each refresh returns a new refresh token, and the old one may
not be used again. Only [one refresh per session runs at a time](src/Bff/Api.cs#L90-L97): two at once would
send the same refresh token twice, which looks exactly like theft. To keep the step short, the lab marks the access
token expired ([a lab-only route](src/Bff/LabRoutes.cs#L15-L18)) instead of waiting five minutes.

On AWS: Cognito's refresh token rotation, off by default, turned on per app client, with a grace period of up to 60
seconds in which the old refresh token still works.

:::step bff-refresh
The BFF refreshes Priya's tokens
Watch for: /api/whoami 200, a different refresh token in the thief's copy after the call, and the bff log line "Refreshed tokens for session ...: new refresh token".
:::

#### A used refresh token comes back

The thief replays the refresh token the BFF has already swapped. RFC 9700 says an issuer that sees that cannot tell
which party is the thief, so it should revoke the active refresh token too. With
`refreshTokenMaxReuse` 0, Keycloak refuses the replay with 400 `invalid_grant`, "Maximum allowed refresh token reuse
exceeded". It also ends the BFF's client session: the BFF's next refresh, with its newest refresh token, is refused
too ("Session doesn't have required client"), so the BFF [ends Priya's session](src/Bff/Api.cs#L104-L112) and
her call gets 401. She is signed out of the app. She is not signed out of Keycloak: a new /login goes straight back to
the callback with a code, no form. The replay gave the thief nothing, and cost Priya her session with this app.

The Amazon Cognito pages do not say what it does when a used refresh token comes back: test it before
you rely on it, as this step does for Keycloak.

:::step refresh-reuse
The thief replays a used refresh token
Watch for: the thief's replay 400 invalid_grant "Maximum allowed refresh token reuse exceeded", then Priya's /api/whoami 401 with the bff log line "Refresh refused (Session doesn't have required client)", and a new /login going straight back to the callback (302).
:::

#### Priya approves, and the Ledger knows it was her

In priya-approves the Ledger had to take Approvals' word for who approved: the body named Priya, the token named only
approvals-svc. The BFF's token names approvals-svc in its audience, so Approvals can now
[exchange it](src/Approvals/Program.cs#L95-L101) at Keycloak for a token made for the Ledger
([RFC 8693 token exchange](src/Approvals/TokenExchange.cs#L15-L44), switched on for
[approvals-svc](code:keycloak/realm-lab.json#L160-L162), to the [`ledger` client](code:keycloak/realm-lab.json#L288-L299)).
The new token has `sub` Priya, `azp` approvals-svc and `aud` ledger, and no `act` claim. The Ledger
[takes the user from `sub`](src/Ledger/Program.cs#L32-L53), refuses a body that names someone else, and records
`vouchedBy` keycloak instead of approvals-svc. It tells the two kinds of token apart by
[the `sid` claim](src/Ledger/Program.cs#L66-L68): an exchanged token keeps the user's session; a client
credentials token has none.

If remove-priya ran before, the step first puts Priya back in approver, has the BFF refresh her token so it carries
the group, and waits 31 s for Approvals' cache of her groups.

On AWS: Cognito token exchange, on the Essentials and Plus plans.

:::step bff-approves
Priya approves Sam's payment through the BFF
Watch for: 200, a ledger entry with vouchedBy keycloak and onBehalfOf Priya, and the approvals log line "Exchanged token claims sent to the ledger" with aud ledger, azp approvals-svc, sub Priya and no act. Up to 31 s more straight after remove-priya.
:::

#### Signing out

[Sign-out](src/Bff/SignOut.cs#L11-L54) is a POST with the same guards as the API. The BFF ends its session,
[revokes the refresh token](src/Bff/SignOut.cs#L26-L37) at Keycloak (RFC 7009), clears the cookie, and answers
with Keycloak's end-session URL for the browser to visit. In Keycloak, revoking the refresh token already ended the
whole sign-in session; the end-session URL still answers 302 to the BFF's /signed-out page. That URL carries the
[ID token as `id_token_hint`](src/Bff/SignOut.cs#L39-L47): the one token the browser ever sees. It says who
signed in; its `aud` is payments-bff, so the gateway would refuse it.

Then the thief tries what it copied before. The old cookie: 401. The old refresh token: refused, "Session not
active". A new sign-in shows Keycloak's form. But the old access token, sent straight to the gateway, still works
until its `exp`: the gateway checks a signature, not a session. That is the five-minute window again.

On AWS: `/oauth2/revoke` for the refresh token, then `/logout`. Cognito's `/logout` ends the sign-in session but does
not revoke tokens, so the revoke is the BFF's job.

:::step bff-sign-out
Priya signs out
Watch for: /logout 200 with revoked true and the cookie cleared, Keycloak's end-session 302 to /signed-out, then 401 for the old cookie, 400 "Session not active" for the old refresh token, the login form at a new sign-in, and the old access token still 200 at the gateway.
:::

### Reset

Reset is a lab tool: as the Postgres superuser and the manage-users client, it empties payments, approvals, the
ledger and the BFF's sessions (the limits stay), forgets the tokens and the browser's and thief's cookies, signs Priya
out of Keycloak, and puts Priya back in the group. Straight after remove-priya, it waits for Approvals' cached "not an
approver" to run out.

:::step reset
Reset
Watch for: the lab back as it started; up to 31 s if remove-priya ran just before.
:::

## At real scale

**Keys, not calls.** The gateway checks a signature with Keycloak's public keys (the JWKS), kept and refreshed now
and then. No request calls the identity provider, which is what makes tokens cheap at any volume. Rotating a key:
Keycloak signs new tokens with a new, higher-priority key at once, and keeps the old one active at a lower priority (it still verifies)
until it is removed. A .NET checker that meets an unknown key id fetches the keys again, at most once every five
minutes. API Gateway's JWT authorizer keeps keys for up to two hours, so AWS says to allow a grace period in which
old and new keys are both valid. Better still, publish the new key before signing with it.

**Regions.** A user pool's `iss` names its primary Region. With two Regions: both trust one issuer, and sign-in
depends on that Region; or each has its own pool and services accept a list of issuers; or Cognito's multi-Region
replication, a replica pool with the same id in one other Region, eventually consistent. With the "updated issuer"
both serve the same keys, and sign-in can fail over. It is a paid add-on (Essentials or Plus) needing a multi-Region
KMS key; the replica cannot create users or do TOTP MFA. Decide before the second Region exists.

**Rules in one place.** When many services share rules (who may approve, read, refund), copies drift. Amazon
Verified Permissions holds policies in Cedar, and a service asks it "may this principal do this to this resource?".
The token says who; the policy store says what.

**Tokens at 1,000 times the requests.** Every request carries a token and every service checks it: CPU, not network, and
fine. What does not scale is asking the identity provider. Approvals asks Keycloak only on approve, after the token-only
checks: fine for one high-risk action, wrong for every request. On Cognito the matching call, AdminListGroupsForUser,
has a default quota of 50 requests a second (it can be raised); 30 million approvals a day is about 350 a second. At 30
million a day the service owns a roles table, kept in step by events from the identity provider (a user left a group),
and reads it like its own data. The staleness window is then the delay of those events, which you can measure and alarm
on.

## What it costs on AWS

From the pages' worked examples: [Cognito](https://aws.amazon.com/cognito/pricing/) and [API
Gateway](https://aws.amazon.com/api-gateway/pricing/), read 2026-12-03, US dollars. The REST examples name US East (N.
Virginia, Ohio), US West (Oregon) and Asia Pacific (Mumbai); the Cognito machine-to-machine one names N. Virginia; the
HTTP API and Cognito user examples name none. Other examples use $0.002925 per token: that is with multi-Region
replication. Check your Region before quoting.

| Item | Rate read |
|---|---|
| Cognito Essentials, users signing in | 10,000 monthly active users free, then $0.015 each |
| Cognito Lite | 10,000 free, then $0.0055 each for the next 90,000, then $0.0046 |
| Cognito machine-to-machine | $0.00225 per token issued, no free tier |
| API Gateway HTTP API | $1.00 per million requests for the first 300 million a month, then $0.90 |
| API Gateway REST API | $3.50 per million for the first 333 million, $2.80 for the next 667 million, then $2.38 |

The sums, for one request per payment at 30 million payments a day, which is 900 million a month:

- HTTP API: 300 million at $1.00 and 600 million at $0.90, about **$840 a month**. A REST API (with its own JWT authorizer,
  or a Cognito user pool or Lambda authorizer): about **$2,753**.
- Users: staff at client companies, not the public. 50,000 monthly active users is a judgement, not a figure from
  anywhere: on Essentials, (50,000 − 10,000) × $0.015 = **$600 a month**.
- Service tokens, kept as Approvals keeps them (a new one about every 270 seconds): about 9,600 a month for each running
  copy, **$21.60**. Fetched once per payment instead, priced in tiers ($0.00225 each for the first 250,000, $0.0015 to
  5 million, then $0.001125): about **$1,015,000 a month**. Keeping the service token is the biggest cost decision on
  this page.

## Further

