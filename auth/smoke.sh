#!/usr/bin/env bash
# Runs every step of the auth lab, in the page's order, against its scenario service, and checks the call that
# decides each one. Stops at the first step that is not as expected. Needs the lab up, curl and jq.
#   auth/smoke.sh                 (about 75 s: some steps wait on purpose)
set -euo pipefail
URL=${SCENARIO_URL:-http://127.0.0.1:8118}

step() {
  echo "-- $1" >&2
  if ! OUT=$(curl -fsS --max-time 95 -X POST "$URL/steps/$1"); then
    echo "FAIL $1: the scenario service did not answer with 2xx" >&2
    exit 1
  fi
  # Every step makes calls, and a step that threw says so: neither is a pass, whatever the statuses say.
  if jq -e '(.said | startswith("The step stopped")) or ((.calls | length) == 0)' >/dev/null <<<"$OUT"; then
    echo "FAIL $1: $(jq -r 'if (.calls | length) == 0 then "no calls" else .said end' <<<"$OUT")" >&2
    exit 1
  fi
}

# check <step> <jq test> <what was expected>
check() {
  if ! jq -e "$2" >/dev/null <<<"$OUT"; then
    echo "FAIL $1: expected $3" >&2
    jq -c '{said, calls: [.calls[] | {to, method, path, status, reason: (.response.body | objects | .reason)}]}' \
      <<<"$OUT" >&2 || echo "$OUT" >&2
    exit 1
  fi
  echo "ok   $1: $3" >&2
}

# The last call to the gateway in this step.
GW='[.calls[] | select(.to == "gateway")] | last'

step sign-in
check sign-in '(.calls | length) == 2 and all(.calls[]; .status == 200)' "two sign-ins, both 200"

step junk-at-the-door
check junk-at-the-door '[.calls[] | select(.to == "gateway") | .status] == [401, 401, 401, 401]' \
  "four calls at the gateway, all 401"

step sam-creates
check sam-creates "$GW | .status == 201" "201 from the gateway"

step sam-approves-own
check sam-approves-own "$GW | .status == 403 and (.response.body.reason | test(\"four eyes\"))" "403 four eyes"

step priya-over-limit
check priya-over-limit "$GW | .status == 403 and (.response.body.reason | test(\"limit\"))" "403 over the limit"

step ana-other-company
check ana-other-company "$GW | .status == 403 and (.response.body.reason | test(\"another company\"))" \
  "403 another company"

step priya-approves
check priya-approves "$GW | .status == 200" "200 from the gateway"

step ledger-direct
check ledger-direct '[.calls[] | select(.to == "ledger")] | last | .status == 401 or .status == 403' \
  "401 or 403 from the ledger"

step remove-priya
check remove-priya '[.calls[] | select(.path == "/whoami")] | last | .status == 200 and .response.body.approverPerToken == true' \
  "/whoami 200 with approverPerToken true"
check remove-priya '[.calls[] | select(.path | test("/approve$"))] | last | .status == 403 and (.response.body.reason | test("no longer"))' \
  "approve 403 no longer an approver"
check remove-priya '[.calls[] | select(.to == "keycloak" and .request.body.grant_type == "refresh_token")] | last | .status == 200 and ((.jwt.groups // []) | index("approver") | not)' \
  "refreshed token without approver"

# The BFF steps. call(from; to; method; path regex): those calls, in order.
CALL='def call(f; t; m; p): [.calls[] | select(.from == f and .to == t and .method == m and (.path | test(p)))];'
# No browser call (request or response) holds any of these tokens of the session, as the thief read them from the
# BFF. Not a blanket "no JWT" test: Keycloak's own KEYCLOAK_IDENTITY cookie is JWT-shaped, and it is Keycloak's
# session cookie on its own host, not a token from the BFF. The ID token may appear in /logout's endSession URL.
NOTOKENS='def notokens(names): [call("thief"; "bff"; "GET"; "^/lab/session-tokens$")[] | .response.body | objects
  | .[names] | strings | select(length > 0)] as $t
  | ($t | length) > 0 and all(.calls[] | select(.from == "browser") | tostring; . as $c | all($t[]; . as $k | $c | contains($k) | not));'

step bff-sign-in
check bff-sign-in "$CALL"'call("browser"; "bff"; "GET"; "^/login$") | last
  | .response.headers["Set-Cookie"] | test("^lab-login=[^;]+; max-age=300; path=/callback; samesite=lax; httponly$")' \
  "/login sets the pre-login cookie lab-login"
check bff-sign-in "$CALL"'call("browser"; "bff"; "GET"; "^/callback") | last
  | (.path | capture("state=(?<s>[^&]+)").s) as $s | .status == 302
  and (.request.headers.Cookie | split("; ") | any(. == "lab-login=" + $s))
  and (.response.headers["Set-Cookie"] | test("(^|, )lab-session=[^;]+; path=/; samesite=strict; httponly"))' \
  "callback 302 with lab-login sent, Set-Cookie lab-session, HttpOnly"
check bff-sign-in "$CALL"'[call("browser"; "bff"; "GET"; "^/api/whoami$")[].status] == [200, 403]' \
  "/api/whoami 200 with X-CSRF, 403 without"

step bff-refresh
check bff-refresh "$CALL"'[call("thief"; "bff"; "GET"; "^/lab/session-tokens$")[].response.body.refresh]
  | length == 2 and all(.[]; type == "string") and .[0] != .[1]' "two different refresh tokens in the thief's copies"
check bff-refresh "$CALL"'call("browser"; "bff"; "GET"; "^/api/whoami$") | last | .status == 200' \
  "/api/whoami 200 after the refresh"
check bff-refresh "$CALL$NOTOKENS"'notokens("access", "refresh", "id")' "no browser call holds the session's tokens"

step refresh-reuse
check refresh-reuse "$CALL"'call("thief"; "keycloak"; "POST"; "/token$") | last | .status == 400
  and .response.body.error == "invalid_grant" and (.response.body.error_description | test("reuse exceeded"))' \
  "the replay 400 invalid_grant, reuse exceeded"
check refresh-reuse "$CALL"'call("browser"; "bff"; "GET"; "^/api/whoami$") | last | .status == 401' \
  "Priya's next call 401"
check refresh-reuse "$CALL"'call("browser"; "keycloak"; "GET"; "/openid-connect/auth[?]") | last | .status == 302' \
  "a new sign-in goes straight back (Keycloak kept her session)"

step bff-approves
check bff-approves "$CALL"'call("browser"; "bff"; "POST"; "/approve$") | last | .status == 200
  and .response.body.ledgerEntry.vouchedBy == "keycloak"' "approve 200, vouchedBy keycloak"

step bff-sign-out
check bff-sign-out "$CALL"'call("browser"; "bff"; "POST"; "^/logout$") | last | .status == 200
  and .response.body.revoked == true' "/logout 200, revoked"
check bff-sign-out "$CALL"'call("thief"; "bff"; "GET"; "^/api/whoami$") | last | .status == 401' "the old cookie 401"
check bff-sign-out "$CALL"'call("thief"; "keycloak"; "POST"; "/token$") | last | .status == 400
  and .response.body.error == "invalid_grant"' "the old refresh token refused"
check bff-sign-out "$CALL"'call("browser"; "keycloak"; "GET"; "/openid-connect/auth[?]") | last | .status == 200' \
  "a new sign-in shows the login form"
check bff-sign-out "$CALL"'call("thief"; "gateway"; "GET"; "^/whoami$") | last | .status == 200' \
  "the old access token still 200 at the gateway"
check bff-sign-out "$CALL$NOTOKENS"'notokens("access", "refresh")' "no browser call holds the access or refresh token"

step reset
check reset '(.calls | length) > 0 and all(.calls[]; .status < 300)' "200, calls made, every call 2xx"

echo "all steps passed" >&2
