#!/usr/bin/env bash
# Runs every step of the outbox lab, in the page's order, against its scenario service, and checks the calls that
# decide each one. Stops at the first step that is not as expected. Needs the lab up, curl and jq.
#   outbox/smoke.sh               (under a minute: some steps wait on purpose, poison about 20 s)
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
  if ! jq -e "$DEFS $2" >/dev/null <<<"$OUT"; then
    echo "FAIL $1: expected $3" >&2
    jq -c '{said, calls: [.calls[] | {to, method, path, status, body: .response.body}]}' <<<"$OUT" >&2 || echo "$OUT" >&2
    exit 1
  fi
  echo "ok   $1: $3" >&2
}

# calls(to; method; path regex): those calls, in order. last(...) of them is the step's final read.
# body: a call's response body. ts: an ISO 8601 time with fractional seconds, as seconds since 1970.
DEFS='def calls(t; m; p): [.calls[] | select(.to == t and .method == m and (.path | test(p)))];
  def pays: calls("api"; "POST"; "^/payments$");
  def payees: calls("api"; "GET"; "^/lab/payments[?]") | last | .response.body;
  def transfers: calls("bank"; "GET"; "^/transfers[?]") | last | .response.body;
  def deliveries: calls("sender"; "GET"; "^/lab/deliveries[?]") | last | .response.body;
  def outcomes: [deliveries[].outcome];
  def depth(q): calls("sqs"; "POST"; "^/" + q + " GetQueueAttributes$") | last | .response.body;
  def ts: (sub("\\.[0-9]+"; "") | sub("\\+00:00$"; "Z") | fromdateiso8601)
    + ((capture("\\.(?<f>[0-9]+)") | ("0." + .f | tonumber)) // 0);'

step dual-write
check dual-write 'calls("api"; "POST"; "^/payments/dual-write$") | last | .status == 500' "the dual-write call 500"
check dual-write 'payees | length == 1' "the payee lookup has 1 payment"
check dual-write 'transfers == []' "the bank has no transfers"

step outbox
check outbox 'pays | last | .status == 201' "create 201"
check outbox 'transfers | length == 1' "1 transfer"
check outbox 'outcomes == ["paid"]' "deliveries [paid]"

step queue-down
check queue-down 'pays | last | .status == 201' "create 201"
check queue-down 'calls("api"; "GET"; "^/lab/outbox[?]") | last | .response.body[0]
  | (.published_at | ts) - (.created_at | ts) >= 3' "the outbox row published 3 s or more after it was written"
check queue-down 'transfers | length == 1' "1 transfer"

step client-retry
check client-retry '[pays[].status] == [0, 201, 422]' "the first call 0, the retry 201, the other body 422"
check client-retry '(pays[1].response.headers["Idempotent-Replayed"] == "true")
  and (pays[1].response.body.id == (payees[0].id))' "the retry replayed, with the saved payment's id"
check client-retry 'payees | length == 1' "the payee lookup has 1 payment"

step racing-retries
# In the order the answers came: the second call's 409 while the first is held, then the first's 201.
check racing-retries '[pays[].status] == [409, 201]' "the second call 409, then the first 201"
check racing-retries 'calls("api"; "GET"; "^/lab/idempotency/") | last | .response.body.status == "in_progress"' \
  "the key read in_progress before the second call"
check racing-retries 'payees | length == 1' "the payee lookup has 1 payment"

step relay-dies
check relay-dies 'outcomes == ["paid", "duplicate"]' "deliveries [paid, duplicate]"
check relay-dies 'transfers | length == 1' "1 transfer"

step bank-slow-no-key
check bank-slow-no-key 'outcomes[0] == "bank-timeout" and outcomes[-1] == "paid"' \
  "deliveries start bank-timeout, end paid"
check bank-slow-no-key 'transfers | length == 2' "2 transfers: money moved twice"

step bank-slow
check bank-slow 'outcomes == ["bank-timeout", "replayed"]' "deliveries [bank-timeout, replayed]"
check bank-slow 'transfers | length == 1' "1 transfer"

step poison
check poison 'outcomes == ["bank-error", "bank-error", "bank-error"]
  and [deliveries[].receive_count] == [1, 2, 3]' "3 deliveries bank-error, receive counts 1, 2, 3"
check poison 'depth("payments-dlq").ApproximateNumberOfMessages == 1' "DLQ visible 1"
check poison 'depth("payments") | .ApproximateNumberOfMessages == 0 and .ApproximateNumberOfMessagesNotVisible == 0' \
  "payments 0 visible, 0 in flight"

step reset
check reset '(.calls | length) > 0 and all(.calls[]; .status < 300)' "every call 2xx"
check reset 'calls("api"; "GET"; "^/lab/payments[?]") | length == 9 and all(.[]; .response.body == [])' \
  "every step's payee lookup empty"
check reset '[depth("payments"), depth("payments-dlq")] | all(.[]; .ApproximateNumberOfMessages == 0
  and .ApproximateNumberOfMessagesNotVisible == 0)' "both queues 0 visible, 0 in flight"

echo "all steps passed" >&2
