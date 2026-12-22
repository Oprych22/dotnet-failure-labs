# Lab 1: auth

Keycloak (realm `lab`), Postgres 17 and the .NET services in `src/`: a YARP gateway, Payments, Approvals, Ledger and
a BFF. The scenario service plays the client for each step on the page (below): for the BFF steps, a
browser and a thief.

| Service | Checks | Does |
| --- | --- | --- |
| gateway | token with `aud` payments-api; logs why a 401 (`no token`, `bad signature`, `expired`, `wrong audience`) | `/payments/{**}` to Payments; `/payments/{id}/approve`, `/whoami` to Approvals |
| payments | token with `aud` payments-api | `POST /payments {amount, currency}` (org and createdBy from the token), `GET /payments/{id}` |
| approvals | token with `aud` payments-api; the rules in `Rules.cs`; the caller's groups now, from Keycloak (`CurrentGroups.cs`, kept 30 s per user; Keycloak unreachable means no) | `POST /payments/{id}/approve`: 200 `{allowed, reason, ledgerEntry}`, 403 `{allowed:false, reason}`, 404 no such payment; `GET /whoami`: the token's claims and `approverPerToken`, never current state |
| ledger | token with `aud` ledger, and `azp == approvals-svc` (else 403, logged); an exchanged token (it has `sid`) names the user in `sub`, and a body `onBehalfOf` that differs is 403 | `POST /entries {paymentId, amount, onBehalfOf?}`: `vouchedBy` keycloak (exchanged token) or approvals-svc (its own token, user from the body) |
| bff | the `lab-session` cookie (else 401) and `X-CSRF: 1` (else 403) on `/api/*` and `/logout` | `GET /login`, `GET /callback` (code flow with PKCE as `payments-bff`, sessions in Postgres schema `bff`); `/api/{**}` to the gateway with the session's access token, refreshed when under 30 s left; `POST /logout` (revoke, then `{revoked, endSession}`); lab only: `GET /lab/session-tokens`, `POST /lab/expire-access` |
| scenario | nothing: it is the client | `POST /steps/<id>` runs one step of `page.md` and answers `{said, calls, trace_id, code}` (LAB-FORMAT.md); `GET /ready`, `GET /last-step`. The one lab port on the host: `127.0.0.1:8118` |

Each listens on 8080 inside the lab only (no host port; the scenario alone is also on 127.0.0.1:8118), answers `/health`, sends traces to `jaeger:4317` and logs
one JSON line per event with `TraceId` and `SpanId`. Payments, Ledger and the BFF create their own tables at start.
Approvals exchanges a token whose `aud` holds approvals-svc (the BFF's) for one made for the ledger; any other gets its
own client credentials token.

## Secrets

Every password and client secret lives in `auth/.env`, which git ignores. Nothing tracked holds
one: `keycloak/realm-lab.json` has `${NAME}` placeholders that Keycloak fills from its environment when it imports
the realm, and `postgres/init.sql` reads the role passwords with psql's `\getenv`.

- Keycloak and Postgres read `.env` whole. A .NET service gets only its own database password, named in
  `compose.yaml` (`DB_PASSWORD: ${PAYMENTS_DB_PASSWORD:?run make-env.sh}`). Approvals also gets the secrets of its
  two clients, as `READER_SECRET` (approvals-reader) and `SVC_SECRET` (approvals-svc). The BFF gets
  `BFF_DB_PASSWORD` (as `DB_PASSWORD`) and `BFF_SECRET` (payments-bff). The scenario gets, by the same names as in
  `.env`: the passwords of sam, priya and ana (it signs them in), `SCENARIO_ADMIN_SECRET` (groups),
  `APPROVALS_SVC_SECRET` (the wrong-audience token of junk-at-the-door), `POSTGRES_PASSWORD` (reset empties the
  tables) and `BFF_SECRET` (the thief of refresh-reuse and bff-sign-out speaks to Keycloak as payments-bff: a lab
  shortcut). It shows each token request and login form with the password and client secret as `(hidden)`.
- The names are in `.env.example`. `./make-env.sh` writes `.env` with `openssl rand -hex 16` for each, and leaves an
  existing `.env` alone. Without `.env`, `up` fails with `env file .../auth/.env not found`.
- The Keycloak console (http://localhost:8117/admin/) logs in as `admin` with `KC_BOOTSTRAP_ADMIN_PASSWORD`
  from `.env`: `grep KC_BOOTSTRAP_ADMIN_PASSWORD auth/.env`.
- The realm is imported at every start (Keycloak runs `start-dev`, data in the container), so a new `.env` takes
  effect at the next `up`. Postgres keeps its data in memory: every start is a fresh database.

## What is in the realm

| Client | Kind | Used for |
| --- | --- | --- |
| `payments-web` | public, direct access grants | the users' tokens: `aud` payments-api, `org`, `groups` |
| `payments-web-short` | as above, access token 2 s | the expired token |
| `approvals-svc` | confidential, client credentials | Approvals calling Ledger: `aud` ledger |
| `approvals-reader` | confidential, `view-users` | Approvals checking a user's groups now |
| `scenario-admin` | confidential, `manage-users` | the scenario service changing groups, and reset |
| `payments-bff` | confidential, standard flow only, PKCE S256 | the BFF signing Priya in: `aud` payments-api and approvals-svc, `org`, `groups` |
| `ledger` | bearer-only | the audience Approvals asks for in token exchange |

Users, with fixed ids (the `sub` claim, and `approvals.limits.user_id`):

| User | id | org | group | limit |
| --- | --- | --- | --- | --- |
| sam | ffa9fbec-0a71-4336-8f05-a0ddeb5b03c1 | acme | creator, approver | |
| priya | decc30ae-6eb3-46ae-8d1b-6ab42315fd8a | acme | approver | 10000 |
| lee | d0efe017-d84a-4a59-953c-017cf66dd3db | acme | approver | 1000000 |
| ana | 5415fe60-f8c1-4cde-95a1-e406c6073aff | globex | approver | 10000 |

Sam is in approver too, with no limit: so his own payment is refused on four eyes, not on "not an approver"
(the rules check the token's group first).

Things Keycloak 26.8 needs that are easy to miss:

- The realm's user profile declares `org`. Since Keycloak 24 an attribute the profile does not know is dropped.
- From 26.8.2 the admin REST API wants the token's `aud` to hold `http://localhost:8117/admin/realms/lab` and its
  scope to hold `kc-admin-api`. `approvals-reader` and `scenario-admin` have the `kc-admin-api` client scope as a
  default scope, so their client credentials tokens carry both.
- `KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true`: services on the `labs` network fetch keys from `http://keycloak:8080`, and
  the issuer stays `http://localhost:8117/realms/lab`.

## Chapter 2 findings (Keycloak 26.8.2)

Probed from a container on the `labs` network with a cookie-keeping session over http, redirects off. Realm changes
behind them: `revokeRefreshToken: true`, `refreshTokenMaxReuse: 0`; client `payments-bff` (confidential, standard
flow only, PKCE S256, redirect `http://bff:8080/callback`, post-logout `http://bff:8080/signed-out`, audience mappers
for `payments-api` and `approvals-svc`, plus `org` and `groups`); `approvals-svc` has
`standard.token.exchange.enabled: "true"`; a new bearer-only client `ledger` (see F4); Postgres role and schema `bff`.

- **F1.** A container on `labs` reaches `http://localhost:8117/realms/lab`: 200. Discovery fetched at
  `http://keycloak:8080` gives `token_endpoint` on `http://keycloak:8080` but `authorization_endpoint`,
  `end_session_endpoint` and `revocation_endpoint` on `http://localhost:8117` (the front-channel host, because of
  `KC_HOSTNAME_BACKCHANNEL_DYNAMIC`). Browser-side calls must use that host throughout.
- **F2.** `GET` of the authorization endpoint (`response_type=code`, `code_challenge`, `S256`, `state`, `nonce`):
  200 with the login form. Cookies: `AUTH_SESSION_ID` (Path `/realms/lab/`, HttpOnly, `SameSite=Lax`), `KC_RESTART`
  (HttpOnly, `SameSite=Lax`), `KC_AUTH_SESSION_HASH` (Max-Age 60, `SameSite=Lax`); none is `Secure`, so a jar keeps
  them over http. The form's `action` is on `localhost:8117`: the jar must be used with that host. (Posting the
  form to the same action but fetching the page from `keycloak:8080` gave 400, cookies are per host.) Posting as
  Priya: 302 to `http://bff:8080/callback?state=..&session_state=..&iss=..&code=..`. Code swap at the token endpoint
  with verifier and secret: 200 (`access_token`, `refresh_token`, `id_token`, `session_state`). Access token:
  `aud` `["payments-api","approvals-svc"]`, `azp` `payments-bff`, `typ` Bearer, `sub` Priya's id, `org` acme,
  `groups` `["approver"]`, `sid` present. ID token: `aud` `payments-bff`. Without `code_challenge`: 302 to the
  callback with `error=invalid_request&error_description=Missing parameter: code_challenge_method&state=..`.
- **F3.** A second authorization request with the same jar: 302 straight to the callback with a code. Single sign-on
  works over http.
- **F4.** First try, `audience=ledger`: 400 `invalid_client`, "Audience not found": standard token exchange wants the
  audience to be a client, and `ledger` was only an audience string. Added a bearer-only client `ledger`. Then
  approvals-svc (secret, `standard.token.exchange.enabled`) with the user's access token as `subject_token`
  (its `aud` holds `approvals-svc`) and `audience=ledger`: 200, `issued_token_type` access_token, no refresh token.
  Claims: `sub` Priya's id, `azp` `approvals-svc`, `aud` `ledger`, `sid` present, `scope` `email profile`, no `act`,
  no `client_id`, no `org`/`groups`. The client credentials token: `sub` the service account's id, `azp`
  `approvals-svc`, `aud` `ledger`, no `sid`, no `act`. So `sub` (user vs service account) and `sid` tell them apart.
- **F5.** Refresh with R1: 200, a new R2. R1 again: 400 `invalid_grant`, "Maximum allowed refresh token reuse
  exceeded". R2 afterwards: 400 `invalid_grant`, "Session doesn't have required client" (the client session was
  removed). The user session itself lives on: a new authorization request goes straight back with a code.
- **F6.** Revocation endpoint with the refresh token and the client's credentials: 200, empty body. Refreshing with it
  after: 400 `invalid_grant`, "Session not active". The revoke ended the whole session: a new authorization request
  then shows the login form.
- **F7.** End-session endpoint is on `http://localhost:8117/realms/lab/protocol/openid-connect/logout`. `GET` with
  `id_token_hint`, `post_logout_redirect_uri=http://bff:8080/signed-out`, `client_id`, `state`: 302 to
  `http://bff:8080/signed-out?state=..`, no confirmation page. A new authorization request then shows the login
  form, and refreshing with the old refresh token: 400 "Session not active".

## Start, check, stop

```
docker compose -p labs-shared -f _shared/compose.yaml up -d --wait
docker compose -p lab-auth -f auth/compose.yaml up -d --wait     # about 25 s
```

The token checks, from the repo root. Secrets come from `.env` and are never printed.

```
set -a; . auth/.env; set +a
KC=http://localhost:8117/realms/lab/protocol/openid-connect/token
jwt() { python3 -c 'import sys,json,base64; t=sys.stdin.read().strip().split(".")[1]; print(json.dumps(json.loads(base64.urlsafe_b64decode(t+"="*(-len(t)%4)))))'; }

# priya on payments-web
curl -s $KC -d grant_type=password -d client_id=payments-web -d username=priya \
  --data-urlencode "password=$PRIYA_PASSWORD" | jq -r .access_token | jwt | jq -c '{iss,aud,sub,org,groups,life:(.exp-.iat)}'
# {"iss":"http://localhost:8117/realms/lab","aud":"payments-api","sub":"decc30ae-...","org":"acme","groups":["approver"],"life":300}

# approvals-svc, client credentials
curl -s $KC -d grant_type=client_credentials -d client_id=approvals-svc \
  --data-urlencode "client_secret=$APPROVALS_SVC_SECRET" | jq -r .access_token | jwt | jq -c '{aud,azp}'
# {"aud":"ledger","azp":"approvals-svc"}

# payments-web-short: a 2 s token
curl -s $KC -d grant_type=password -d client_id=payments-web-short -d username=priya \
  --data-urlencode "password=$PRIYA_PASSWORD" | jq -c '{expires_in}'
# {"expires_in":2}

# approvals-reader reads priya's groups through the admin API (403 if it tries to change them)
T=$(curl -s $KC -d grant_type=client_credentials -d client_id=approvals-reader \
  --data-urlencode "client_secret=$APPROVALS_READER_SECRET" | jq -r .access_token)
curl -s -H "Authorization: Bearer $T" \
  http://localhost:8117/admin/realms/lab/users/decc30ae-6eb3-46ae-8d1b-6ab42315fd8a/groups | jq -c '[.[].name]'
# ["approver"]

# the database
docker compose -p lab-auth -f auth/compose.yaml exec -T postgres psql -U postgres -d lab -c 'select * from approvals.limits'

docker stats --no-stream lab-auth-keycloak-1 lab-auth-postgres-1   # about 450-490 MB of 608 + 80 MB of 192
```

A payment through the gateway, from inside the lab (the gateway has no host port), with sam's token:

```
T=$(curl -s $KC -d grant_type=password -d client_id=payments-web -d username=sam \
  --data-urlencode "password=$SAM_PASSWORD" | jq -r .access_token)
docker run --rm --network lab-auth_default curlimages/curl -s -X POST http://gateway:8080/payments \
  -H "Authorization: Bearer $T" -H 'Content-Type: application/json' -d '{"amount":5000,"currency":"GBP"}'
# {"id":"...","amount":5000,"currency":"GBP","org":"acme","createdBy":"ffa9fbec-0a71-4336-8f05-a0ddeb5b03c1"}
curl -s 'http://localhost:8116/api/traces?service=gateway&limit=1' | jq -r '.data[0].spans[].operationName'
# POST /payments/{**rest}, POST, POST /payments, postgresql (and the JWKS GETs on a service's first call)
```

An approval, with priya's token (one approval per payment: a second is 403 `already approved`):

```
P=$(curl -s $KC -d grant_type=password -d client_id=payments-web -d username=priya \
  --data-urlencode "password=$PRIYA_PASSWORD" | jq -r .access_token)
docker run --rm --network lab-auth_default curlimages/curl -s -X POST http://gateway:8080/payments/<id>/approve \
  -H "Authorization: Bearer $P"
# {"allowed":true,"reason":"approver, same company, ...","ledgerEntry":{"id":"...","onBehalfOf":"decc30ae-...","writtenBy":"approvals-svc"}}
docker compose -p lab-auth -f auth/compose.yaml logs approvals | grep -E 'Decision|Service token claims'
```

Its trace: gateway, then approvals reading the payment (payments, postgres), its limit (postgres), a token and the
user's groups (keycloak), its own row in `approvals.approvals`, a service token (keycloak) and the ledger entry.

## The steps, and the smoke test

The page's steps are the scenario's: `sign-in`, `junk-at-the-door`, `sam-creates`, `sam-approves-own`,
`priya-over-limit`, `ana-other-company`, `priya-approves`, `ledger-direct`, `remove-priya`, then the BFF's
`bff-sign-in`, `bff-refresh`, `refresh-reuse`, `bff-approves`, `bff-sign-out`, and `reset`. Each runs in one
trace (`trace_id`), which the gateway and services join. Tokens are kept in the scenario between steps; a step that
needs one it does not have signs the user in first, and one that needs Sam's 5,000 payment makes it. The BFF steps
keep the browser's cookie between steps the same way, and sign Priya in at the BFF if there is no session.

- `junk-at-the-door` waits 8 s: the short token lives 2 s and the services allow 5 s of clock skew.
- `remove-priya` waits 31 s between removing her and approving with her old token, so Approvals' 30 s cache of
  her groups cannot answer from before the removal. About 32 s in all.
- `bff-sign-in` straight after `remove-priya` shows `groups []`. `bff-approves` puts Priya back in approver if she is
  out, expires the BFF's access token so the refresh carries the group, and waits out Approvals' cache (31 s).
- `refresh-reuse` runs `bff-refresh` first if there is no used refresh token to replay.
- `reset` empties payments, approvals (not limits), the ledger and the BFF's sessions, drops the tokens and both
  cookie jars, ends Priya's Keycloak sessions and puts her back in approver. If `remove-priya` ran less than 31 s
  before, it waits out the rest, so Approvals has forgotten "not an approver" before the next `priya-approves`.
- Memory (`mem_limit`, 1,504 MB in all): keycloak 608, postgres 192, approvals 160, payments and ledger 128 each,
  gateway, scenario and bff 96 each. Seen after two smoke runs (2026-12-04): keycloak 488 MB (84.7 % of the 576 it had
  then, so raised to 608), bff, gateway and scenario 54-56 MB (56-58 %), the rest under 45 %. Again after two smoke
  runs with the pre-login cookie (2026-12-04): keycloak 469 MB (77 %), bff 64 MB (67 %), gateway 61 MB (64 %),
  scenario 52 MB (55 %), the rest under 47 %.

```
auth/smoke.sh      # every step in order, checks the call that decides each; about 75 s; run it twice
```

## Tests

No .NET SDK on the host: the xUnit tests run in the SDK container, as you, so no root-owned `bin/` or `obj/`.

```
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/nuget -v lab-auth-nuget:/nuget \
  -v "$PWD/auth/src:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Lab.sln
```

The volume `lab-auth-nuget` caches packages; make it once and give it to your user:
`docker volume create lab-auth-nuget && docker run --rm -v lab-auth-nuget:/nuget alpine chown "$(id -u):$(id -g)" /nuget`.

Stop:

```
docker compose -p lab-auth -f auth/compose.yaml down
docker compose -p labs-shared -f _shared/compose.yaml down
```
