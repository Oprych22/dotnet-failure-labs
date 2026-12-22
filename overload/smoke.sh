#!/usr/bin/env bash
# Runs every step of the overload lab, in the page's order, against its scenario service, and checks the calls that
# decide each one. Stops at the first step that is not as expected. Needs the lab up, curl and jq.
#   overload/smoke.sh               (under a minute: breaker waits out its 5 s break, rate-limit its Retry-After)
# Counts and durations that depend on timing are checked as bounds; README "What the running lab did" has the figures.
set -euo pipefail
URL=${SCENARIO_URL:-http://127.0.0.1:8118}

step() {
  local started=$EPOCHREALTIME
  if ! OUT=$(curl -fsS --max-time 95 -X POST "$URL/steps/$1"); then
    echo "FAIL $1: the scenario service did not answer with 2xx" >&2
    exit 1
  fi
  echo "-- $1 ($(awk "BEGIN { printf \"%.1f\", $EPOCHREALTIME - $started }") s)" >&2
  # Every step makes calls; a step that threw, or could not undo a toxic or a fault, says so: none of that is a pass,
  # whatever the statuses say.
  if jq -e '(.said | startswith("The step stopped") or contains("The clean-up failed")) or ((.calls | length) == 0)' \
    >/dev/null <<<"$OUT"; then
    echo "FAIL $1: $(jq -r 'if (.calls | length) == 0 then "no calls" else .said end' <<<"$OUT")" >&2
    exit 1
  fi
}

# check <step> <jq test> <what was expected>
check() {
  if ! jq -e "$DEFS $2" >/dev/null <<<"$OUT"; then
    echo "FAIL $1: expected $3" >&2
    jq -c '{said, calls: [.calls[] | {to, method, path, status, ms: .response.ms, body: .response.body}]}' <<<"$OUT" >&2 \
      || echo "$OUT" >&2
    exit 1
  fi
  echo "ok   $1: $3" >&2
}

# calls(to; method; path regex): those calls, in the order their answers came.
# pays: the payments sent through the gateway; large/small by amount; key(k) by API key; pipeline(p) by Lab-Pipeline.
# reason, ms: a payment's refusal reason and its duration as the scenario measured it.
# fraud, inflight, breakers: every read of Fraud's count, Payments' in-flight count and its breakers, in order.
DEFS='def calls(t; m; p): [.calls[] | select(.to == t and .method == m and (.path | test(p)))];
  def pays: calls("gateway"; "POST"; "^/payments$");
  def large: [pays[] | select(.request.body.amount == 500)];
  def small: [pays[] | select(.request.body.amount == 50)];
  def key(k): [pays[] | select(.request.headers["X-Api-Key"] == k)];
  def pipeline(p): [pays[] | select(.request.headers["Lab-Pipeline"] == p)];
  def reason: .response.body.reason;
  def ms: .response.ms;
  def fraud: [calls("fraud"; "GET"; "^/lab/calls$")[] | .response.body.calls];
  def inflight: [calls("payments"; "GET"; "^/lab/inflight$")[] | .response.body.inflight];
  def breakers: [calls("payments"; "GET"; "^/lab/breaker$")[] | .response.body];'

step healthy
check healthy '[pays[].status] == [201, 201]' "two payments 201"
check healthy 'fraud | last == 1' "Fraud calls 1"

step no-timeout
check no-timeout 'inflight[0] == 10' "in-flight read 10"
check no-timeout 'small | length == 1 and (.[0] | .status == 503 and reason == "capacity" and ms < 500)' \
  "the small payment 503 capacity, ms < 500"
check no-timeout 'large | length == 10 and all(.[]; .status == 503 and reason == "unreachable")' "ten 503 unreachable"

step timeout
check timeout 'large | length == 10 and all(.[]; .status == 503 and reason == "timeout" and ms >= 900 and ms < 2500)' \
  "ten 503 timeout, each 900 <= ms < 2500"
check timeout 'small | length == 1 and .[0].status == 201' "the small payment 201"

step retry
check retry '[pays[].status] == [201]' "payment 201"
check retry 'fraud | last == 3' "Fraud calls 3"

step breaker
check breaker 'pays | length == 7 and ([.[:5][] | .status == 503 and reason == "fraud-error"] | all)
  and (.[5] | .status == 503 and reason == "circuit-open" and ms < 100)' \
  "five fraud-error then one circuit-open (ms < 100)"
check breaker 'breakers[0].breaker == "open"' "breaker read open"
check breaker 'pays[6].status == 201 and (breakers | last | .breaker == "closed")' "trial payment 201; then closed"

step retry-storm
check retry-storm 'fraud[0] >= 100' "run A Fraud calls >= 100 (120 when nothing is cut short)"
# Run B: the breaker opens on the fifth failure, so at least 5 reach Fraud. Not always all ten first attempts: Fraud
# refuses in a millisecond, and an attempt that comes after the fifth failure meets the open breaker (README).
check retry-storm 'fraud[1] >= 5 and fraud[1] <= 40' "run B Fraud calls 5 to 40"

step rate-limit
check rate-limit 'key("noisy-trial") | length == 21 and (.[:20] | ([.[] | select(.status == 201)] | length) as $ok
  | ($ok == 5 or $ok == 6) and ([.[] | select(.status != 201)] | length == 20 - $ok
  and all(.[]; .status == 429 and (.response.headers["Retry-After"] // "") != "")))' \
  "noisy 201 count 5 or 6, the rest 429 with Retry-After"
check rate-limit '[key("quiet-trial")[].status] == [201, 201]' "quiet two 201"
check rate-limit 'key("noisy-trial") | last | .status == 201' "noisy's last 201"

step bulkhead
check bulkhead 'large | length == 7 and ([.[] | select(.status == 201)] | length == 4)' "four large 201"
check bulkhead '[large[] | select(.status != 201)] | length == 3
  and all(.[]; .status == 503 and reason == "bulkhead-full" and ms < 200)' "three bulkhead-full, ms < 200"
check bulkhead 'small | length == 3 and all(.[]; .status == 201 and ms < 200)' "three small 201, ms < 200"
check bulkhead 'all(pays[]; reason != "capacity")' "no capacity"

step reset
check reset '(.calls | length) > 0 and all(.calls[]; .status >= 200 and .status < 300)' "every call 2xx"
check reset 'fraud | last == 0' "Fraud calls 0"
check reset 'breakers | last | .breaker == "closed" and .standard == "closed"' "both breakers closed"
check reset 'inflight | last == 0' "in-flight 0"

echo "all steps passed" >&2
