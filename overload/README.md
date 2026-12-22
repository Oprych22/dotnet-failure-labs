# Lab 3: Overload

Timeouts, retries, circuit breakers and limits around one slow dependency. Built, smoke-tested and checked live (2026-12-05): the stack runs and the
scenario has all nine steps (`healthy`, `no-timeout`, `timeout`, `retry`, `breaker`, `retry-storm`, `rate-limit`,
`bulkhead`, `reset`); `smoke.sh` runs them, and `page.md` explains each. 

| Service | Owns | Does |
| --- | --- | --- |
| gateway | a token bucket per API key, in memory | YARP: `/payments` to Payments, `X-Api-Key` and `Lab-Pipeline` passed on. Keys `acme` (plan `standard`, 100 tokens, 100 a second) and `noisy-trial`, `quiet-trial` (plan `trial`, 5 tokens, 1 a second); no queue. Unknown key 401; no token 429 `{error, plan}` with `Retry-After`. Lab only: `POST /lab/reset` (full buckets) |
| payments | its in-flight count and two breakers, in memory | `POST /payments {amount, currency, payee}` with `Lab-Pipeline` (`none`, `timeout`, `retry`, `breaker`, `standard`, `bulkhead`): under £100 201 `not-checked`; else Fraud through that pipeline: 201 `{id, amount, verdict, fraud_ms}`, or 503 `{error, reason}` with `Retry-After: 1`. Capacity 10 requests, no queue: 503 `capacity` at the door. Lab only: `GET /lab/inflight`, `GET /lab/breaker`, `POST /lab/reset` (waits for in-flight 0, up to 10 s; closes the breakers) |
| toxiproxy | the proxy `fraud` (8666 to fraud:8080) | Toxiproxy 2.12.0, loaded from `toxiproxy/toxiproxy.json`. The scenario uses its API (8474): a `latency` toxic, disabling the proxy, `POST /reset`. No UI, no host port |
| fraud | a count of the calls it received, in memory | `POST /check` answers `{verdict: "ok", score}`. Lab only: `GET /lab/calls`, `POST /lab/reset` (count 0, faults cleared), `POST`/`DELETE /lab/faults` (`fail: n` refuses the next n calls with 503, `fail: true` every call) |
| scenario | nothing: it is the client | `POST /steps/<id>` runs one step of `page.md` and answers `{said, calls, trace_id, code}` (LAB-FORMAT.md); every call's response part carries `ms`, its duration as the scenario measured it. `GET /ready`, `GET /last-step`. The one lab port on the host: `127.0.0.1:8118` |

Each .NET service listens on 8080 inside the lab only, answers `/health`, sends traces to `jaeger:4317` and logs one
JSON line per event with `TraceId` and `SpanId`. The scenario posts every payment to the gateway with key `acme` (the rate-limit step uses `noisy-trial` and `quiet-trial`), so a
step's trace runs gateway, payments, toxiproxy, fraud. Every step but `reset` first runs the same clean-up quietly (not
in its calls, not in its trace): Toxiproxy `POST /reset`, then `POST /lab/reset` on the gateway, Payments and Fraud.
A step's toxic is removed (Toxiproxy `POST /reset`) and Fraud's faults cleared in a `finally`. Waits read every 250 ms
(only the last read stays in `calls`) with a 20 s deadline; on the deadline the step answers 200 with `said` naming
what it waited for and what it last saw. Toxiproxy's image has no shell, wget or curl; its healthcheck is its own
`toxiproxy-cli inspect fraud`.

## Start, check, stop

From the repo root, with no other lab running:

```
docker compose -p labs-shared -f _shared/compose.yaml up -d --wait
docker compose -p lab-overload -f overload/compose.yaml up -d --build --wait
curl -sX POST 127.0.0.1:8118/steps/healthy | jq
overload/smoke.sh
docker compose -p lab-overload -f overload/compose.yaml down
```

## What the running lab did (2026-12-05)

Each step run twice in page order, then alone in another order (`retry`, `timeout`, `no-timeout`, `healthy` after
`reset`). Same outcomes every time.

- `healthy`: the £500 payment 201 `ok` (177 ms on the first call after start, 3 to 9 ms after), the £50 one 201
  `not-checked` in 1 to 7 ms; Fraud counted 1.
- `no-timeout`: in flight read 10 on the second poll (about 255 ms). The £50 payment was 503 `capacity` in 2 to 6 ms.
  Disabling the proxy ended the ten at once: 503 `unreachable`, 260 to 281 ms after they were sent. Fraud counted 10
  (the toxic holds the answer, not the request). Payments' log has "Turned away: capacity full (10 in flight)" and ten
  "refused: unreachable" lines under the step's trace id. The step takes 0.3 s, or 5.3 s when the closing Toxiproxy
  `POST /reset` is slow (below).
- `timeout`: the ten 503 `timeout` 1.01 to 1.04 s after they were sent; in flight 0 at the first read; the £50
  payment 201 in 2 to 4 ms; Fraud counted 10. About 1 s.
- `retry`: 201 `ok` in 298 to 574 ms; Fraud counted 3. Payments' log: "Retry 1 after 275 ms: 503", "Retry 2 after
  115 ms: 503" (jittered delays, so the second can be shorter than the first).
- `reset`: toxiproxy 204, gateway, payments, fraud 200; Fraud 0, both breakers closed, in flight 0.

The other four, each run six times (three `smoke.sh` runs, then three alone), and `retry-storm` twelve more times
alone. Same outcomes every time unless a range is given.

- `breaker`: the five 503 `fraud-error` in 1 to 3 ms each, the sixth 503 `circuit-open` in 1 ms; Fraud counted 5 and
  the breaker read `open`. 5.25 s after the fifth answer it still read `open` (as "What Polly did" says); the trial
  payment was 201 `ok` in 2 to 7 ms and the breaker then read `closed`; Fraud counted 6. The step takes 5.3 s.
- `retry-storm`: run A (`retry`) counted 120 at Fraud every time (12 per payment: the client's 3 tries times
  Payments' 4 attempts), the ten 503 `fraud-error` after 3.1 to 3.7 s. Run B (`standard`) counted 10 in most runs
  and 6, 8 or 9 in some (0.6 to 1 per payment), never more than 10: the ten finally 503 `circuit-open` after 650 to
  690 ms, and the breaker read `open` at the end. Fraud refuses in a millisecond, so the fifth failure can open the
  breaker before the last of the ten first attempts arrive; those meet the open breaker and never reach Fraud. So
  `smoke.sh` checks run B from 5 (the failures it takes to open) to 40, not from 10. The step takes 3.6 to 4.3 s.
- `rate-limit`: noisy got 5 × 201 and 15 × 429 with `Retry-After: 1` every time (no burst crossed a refill: the
  key's bucket is made by the burst's first call, so its first refill is a second away); the 429s came from the
  gateway in 0 to 38 ms. Quiet got 2 × 201. A wait of exactly the 1 s Retry-After was not enough: the 21st noisy
  payment got 429 (below), so the scenario waits Retry-After plus 250 ms, and then it got 201. The step takes 1.3 s.
- `bulkhead`: four £500 201 `ok` in 506 to 513 ms; three 503 `bulkhead-full` in 6 to 13 ms; the three £50 201
  `not-checked` in 6 to 12 ms; none refused `capacity`; Fraud counted 4. The step takes 0.5 s.
- `smoke.sh`, three runs in a row with the final code: all nine passed each time, in 18.3, 18.2 and 17.8 s
  (`no-timeout` 5.3 s each time: the slow Toxiproxy reset below). Three earlier runs took 17.9, 17.8 and 12.8 s
  (`no-timeout` 0.3 s in the last).
- One trace per step: Jaeger holds scenario, gateway, payments and fraud spans under the step's trace id, and
  `docker compose logs` lines of all four carry it.
- Memory, measured 2026-12-05 with `docker stats --no-stream` straight after `smoke.sh` (all steps passed): gateway
  47 MiB, payments 52, fraud 42, scenario 43 (each of 96), toxiproxy 8 (of 32). The lab uses about 192 MiB of the
  416 MiB it is allowed, well under the 1.5 GB budget; the shared Jaeger 83 MiB of 256.

## Tests

`overload/test.sh` starts a throwaway Toxiproxy 2.12.0 (`toxi`, loaded from `toxiproxy/toxiproxy.json`) and runs
`dotnet test` in an SDK container named `runner` on the same network. Apps hosted in the test process (`Upstream`) are
reached by Toxiproxy as `runner:<port>`, and the tests reach proxies as `toxi:<port>`. Extra arguments go to
`dotnet test`.

## What Toxiproxy did

Checked by `ToxiproxyFacts` against the real 2.12.0, 2026-12-05. All five held as the spec expected.

- A `latency` toxic on the downstream holds the answer: a call through the proxy takes at least the latency, and the
  upstream sees the request at once.
- A toxic added after a connection is open and pooled still applies to the next call on that connection. A short
  `PooledConnectionLifetime` is not needed.
- Disabling the proxy refuses new connections (`HttpRequestException`).
- Disabling the proxy ends calls in flight: a call held by a 30 s toxic fails within 2 s of the disable.
- `POST /reset` enables every proxy and removes every toxic: a call after it is fast and succeeds.
- A proxy created with listen `0.0.0.0:0` is given a free port, which the create answer reports in `listen`.
- Seen in the running lab, not in a test: removing a latency toxic (or `POST /reset`) just after the proxy was
  disabled while it held a call can take 5.0 s to answer. Without a held call, or about 6 s after the disable, it
  answers in a millisecond. In `no-timeout` it happened on two runs of three.

## What the gateway did

Seen in the running lab, 2026-12-05, not in a test.

- A trial key's first token comes back 1.10 to 1.14 s after its bucket was made (eight runs: 5 calls at once, then
  calls until a 201), though the gateway's 429s say `Retry-After: 1`. The cause, from .NET's
  source (dotnet/runtime, branch `release/10.0`, read 2026-12-05): `RateLimitPartition.GetTokenBucketLimiter` turns
  each bucket's own `AutoReplenishment` off ("We will instead have our own internal Timer handling all of them"), and
  `DefaultPartitionedRateLimiter` calls `TryReplenish` on every bucket from one timer every 100 ms. So a refill lands
  on the first tick after the whole second, up to about 0.1 s late. A client that waits exactly `Retry-After` can be
  refused again; the scenario waits 250 ms more.

## What Polly did

Checked by `PipelineTests` against Polly 8 (Microsoft.Extensions.Http.Resilience 10.11.1), 2026-12-05.

- The breaker opens on the fifth failure in a row (ratio 0.5, minimum 5): the sixth payment is refused
  `circuit-open` in a millisecond or two, and Fraud's count stays 5.
- During the 5 s break and after it, `GET /lab/breaker` reads `open`: at 0, 2.5, 4.75 and 5.25 s. Reading the
  state does not move it. The breaker goes half-open only when the next call comes (the log says "Breaker breaker
  half-open"); that call is the trial, and its success closes the breaker. So the `breaker` step sends after 5 s
  rather than polling for half-open, which it would never see.
- `standard` does not retry an open circuit. With Fraud failing, the first payment reaches Fraud 4 times (one try,
  three retries). The second payment's first try is the fifth failure and opens the breaker; its retry meets the
  open circuit and stops: `circuit-open`, Fraud's count 5. The third is refused at once, with no retry delays.
- The bulkhead lets 4 calls through at once and refuses the fifth at once (`bulkhead-full`), with no queue.
- `Breakers` (a singleton) holds each breaker's state provider and manual control. The resilience registry builds
  each named pipeline once and keeps it, so the breaker survives `IHttpClientFactory` rotating its handlers (from the
  library's design; not tested here: a test would wait out the 2 minute handler lifetime). A state provider can be
  attached to one breaker only, so a rebuilt pipeline would fail loudly rather than lose the state quietly.
