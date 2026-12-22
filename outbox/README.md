# Lab 2: outbox and idempotency

A .NET payments stack with Postgres 17 and ElasticMQ (an SQS stand-in). All ten steps of `page.md` run: `dual-write`,
`outbox`, `queue-down`, `client-retry`, `racing-retries`, `relay-dies`, `bank-slow-no-key`, `bank-slow`, `poison`,
`reset`.

| Service | Owns | Does |
| --- | --- | --- |
| api | schema `api` (payments, outbox, idempotency), role `api` | `POST /payments` (`Idempotency-Key` required: payment, outbox row and key in one transaction; replay, 409 in progress, 422 other body), `GET /payments/{id}`; lab only: `POST /payments/dual-write`, `GET /lab/payments?payee=`, `/lab/outbox?payment=`, `/lab/idempotency/{key}`, `POST /lab/reset`. Faults `publishFails`, `answerLost`, `holdBeforeCommit` |
| relay | nothing (connects as role `api`) | every 500 ms takes up to 10 unpublished outbox rows (`FOR UPDATE SKIP LOCKED`), sends each to `payments` with `traceparent` and `payment-id` attributes, marks it and the payment `sent`. Faults `queueDown: seconds`, `dieAfterSend: n` |
| sender | schema `sender` (inbox, deliveries), role `sender` | receives one message at a time from `payments` (wait 1 s); inbox hit: `duplicate`; else `POST /transfers` at the bank with `Idempotency-Key: <payment id>`, 2 s timeout; records every delivery. Lab only: `GET /lab/deliveries?payment=`, `POST /lab/reset`. Fault `noIdempotencyKey` |
| bank | schema `bank` (transfers), role `bank` | `POST /transfers` (a seen key answers the first transfer with `replayed: true`), `GET /transfers?payment_ref=`; lab only: `POST /lab/reset`. Faults `slow: n`, `failPayee` |
| elasticmq | queues `payments` (visibility 5 s, to `payments-dlq` after 3 receives) and `payments-dlq` | SQS API on 9324, no UI |
| scenario | nothing: it is the client, and has no password | `POST /steps/<id>` runs one step of `page.md` and answers `{said, calls, trace_id, code}` (LAB-FORMAT.md); `GET /ready`, `GET /last-step`. The one lab port on the host: `127.0.0.1:8118` |

Each .NET service listens on 8080 inside the lab only, answers `/health`, sends traces to `jaeger:4317` and logs one
JSON line per event with `TraceId` and `SpanId`. Every service has `POST`/`DELETE /lab/faults`. Every step but `reset`
first runs the same clean-up quietly (not in its calls, not in its trace): `POST /lab/reset` on api, sender and bank,
`DELETE /lab/faults` on the relay, `PurgeQueue` on both queues. Each step uses its own payee (`Supplier <step id>`).
The scenario's waits read every 250 ms (only the last read stays in `calls`) with a 20 s deadline; on the deadline the
step answers 200 with `said` naming what it waited for and what it last saw, and its faults are cleared.

## Faults

Set by a step with `POST /lab/faults` on one service, cleared with `DELETE /lab/faults` in a `finally`, and by every
step's clean-up. The services have no host port, so only the shared `labs` network (which every lab joins, one lab at a time) reaches these routes.

| Service | Fault | What really happens | Step |
| --- | --- | --- | --- |
| api | `publishFails: true` | the dual-write's SQS client points at `http://elasticmq:1`, no retries: connection refused | dual-write |
| api | `answerLost: true` | the payment commits, then the API waits 3 s before answering (the client gives up at 1.5 s) | client-retry |
| api | `holdBeforeCommit: true` | the key is stored `in_progress`, then the API waits 3 s before the payment transaction | racing-retries |
| relay | `queueDown: seconds` | from the first poll that sees it, sends go to `http://elasticmq:1` for that long; then it sets itself to 0 | queue-down |
| relay | `dieAfterSend: n` | the next n rows are sent, then the relay throws before marking them; the transaction rolls back | relay-dies |
| sender | `noIdempotencyKey: true` | the bank is called without `Idempotency-Key` | bank-slow-no-key |
| bank | `slow: n` | the next n new transfers are stored and committed, then answered after 3 s | bank-slow-no-key, bank-slow |
| bank | `failPayee: "<name>"` | 500 for every transfer to that payee (`true`: every payee) | poison |

## Start, check, stop

```
docker compose -p labs-shared -f _shared/compose.yaml up -d --wait
(cd outbox && ./make-env.sh)
docker compose -p lab-outbox -f outbox/compose.yaml up -d --build --wait     # about 25 s once built
curl -sX POST 127.0.0.1:8118/steps/outbox | jq
docker compose -p lab-outbox -f outbox/compose.yaml down
docker compose -p labs-shared -f _shared/compose.yaml down
```

## What the running lab did (2026-12-04)

- Roles: each service's role owns its schema (init.sql) and has no `CREATE` on the database. `CREATE SCHEMA IF NOT
  EXISTS` checks that privilege before it looks, so it failed at start ("permission denied for database lab"); the
  services now create the schema only when it is missing (`Tests/RoleTests.cs`).
- `queue-down` (`queueDown: 4`): the relay logged `Could not publish <payment id>: Connection refused (elasticmq:1)`
  eight times (once per 500 ms poll), each with the step's trace id, and each `publish payment` span is an error with
  that description. The row was published 4.1 to 4.3 s after it was written; the API answered 201 in 3 ms.
- `outbox`: the row waited 0.1 to 0.3 s before the relay published it; the whole step takes about 0.5 s.
- `client-retry`: the first call is 0 after 1.5 s; the retry is answered from the stored key (201,
  `Idempotent-Replayed: true`, same payment id), and the same key with another amount is 422.
- `racing-retries`: the key reads `in_progress` on the first poll; the second call is 409 at once, the first 201
  after 3.0 s; one payment. The page's calls list answers in the order they came, so the 409 comes before the 201.
- `relay-dies`: the sender gets two separate messages (receive count 1 each): `paid`, then `duplicate` from the inbox;
  one transfer. About 1 s.
- `bank-slow-no-key` / `bank-slow`: `bank-timeout` (receive 1), then `paid` (2 transfers) or `replayed` (1 transfer)
  on receive 2; about 5.5 s each.
- `poison`: the bank's `failPayee` refused every payee whatever the name; now a name refuses that payee only
  (`Tests/BankTests.cs`). Three `bank-error` deliveries (receive counts 1, 2, 3), then the DLQ holds 1; about 15.5 s.
- `smoke.sh` runs all ten steps in about 38 s.
- One trace per step: Jaeger holds api, relay, sender and bank spans under the step's trace id (relay through the
  outbox row's `traceparent`, sender through the message attribute), and `docker compose logs` lines of all four carry it.

## Secrets

Only the four database passwords (`POSTGRES_PASSWORD`, `API_DB_PASSWORD`, `SENDER_DB_PASSWORD`, `BANK_DB_PASSWORD`)
live in `outbox/.env`, which git ignores. `./make-env.sh` writes it from `.env.example`. ElasticMQ takes dummy AWS
credentials (`x` / `x`) and does not check them.

## Tests

The tests need a real Postgres and ElasticMQ. `outbox/test.sh` starts throwaway ones on a network called
`lab-outbox-test`, runs `dotnet test Lab.sln` in the .NET SDK container (NuGet cached in the volume
`lab-outbox-nuget`) and removes everything afterwards. Extra arguments go to `dotnet test`:
`outbox/test.sh --filter QueueFacts`. No lab stack needs to be up. `page.md` is mounted beside `src/`, so
`ScenarioTests.Ids_match_the_page` can check the page's `:::step` ids against `Steps.Ids`.

## What ElasticMQ did

`src/Tests/QueueFacts.cs` holds what the page may claim about ElasticMQ 1.7.1 (image
`softwaremill/elasticmq-native:1.7.1`, config mounted at `/opt/elasticmq.conf`, SQS API on 9324, no UI).

- Queue URLs: with `node-address { host = "*" }` the URL host is the one the caller used, so `elasticmq` in the lab and
  `sqs` in the tests both work from the same config. No URL rewriting is needed.
- Redrive differs in timing from a naive reading: after three receives the message is still on the main queue, visible
  again. It moves to the dead-letter queue on the next receive attempt (which returns nothing), not in the background.
  The SQS developer guide (read 2026-12-04) says only that a message moves once received `maxReceiveCount` times, not
  at which moment; the page says not to build on it. So "goes
  to the DLQ after 3 receives" means "after 3 receives and the next poll"; the sender's poll loop provides that poll.
- `ApproximateReceiveCount` counts 1, 2, 3 on successive receives, when asked for as a system attribute. The `poison`
  step shows it live: three receives (1, 2, 3), then the DLQ holds the message and `payments` reads 0 and 0 in flight.
- A String message attribute (`traceparent`) comes back when named in `MessageAttributeNames`.
- `PurgeQueue` empties both visible and in-flight messages at once (`ApproximateNumberOfMessages` and
  `...NotVisible` both read 0).
- The AWS SDK (AWSSDK.SQS 4.x) speaks the SQS JSON protocol; ElasticMQ 1.7.1 accepts it. Set `ServiceURL` and
  `AuthenticationRegion` only: also setting `RegionEndpoint` makes the SDK ignore the ServiceURL and call real AWS
  ("The security token included in the request is invalid").
- No UI: neither the native nor the JVM image serves one on 9325 by default, so the lab has no console on 8117 and the
  page shows the queues through the scenario's own `GetQueueAttributes` calls.

## Memory

Measured 2026-12-04 with `docker stats` right after `smoke.sh` (all ten steps, 38 s): api 76 MB, sender 60, relay
55, scenario 54, bank 52 (each of 96), postgres 115 (of 192), elasticmq 44 (of 64). The lab uses about 455 MB of the
724 MB it is allowed; the shared Jaeger 61 MB of 256.
