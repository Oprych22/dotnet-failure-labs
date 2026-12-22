# .NET failure labs

Three small payment systems in C#/.NET 10 that you can start, break on purpose and watch. Each one runs real services in
Docker, and every step shows the calls made, with one OpenTelemetry trace across all the services.

| Lab | The question | Try |
|---|---|---|
| [outbox](outbox/page.md) | How is a payment sent to a bank exactly once when every hop can fail or repeat? | `relay-dies`, `bank-slow-no-key` then `bank-slow`, `poison` |
| [overload](overload/page.md) | What do timeouts, retries, breakers, rate limits and bulkheads each do about one slow dependency? | `no-timeout`, `retry-storm`, `bulkhead` |
| [auth](auth/page.md) | Who does a token say you are, and what happens when that changes? | `remove-priya`, `refresh-reuse`, `bff-sign-out` |

Good places to start reading:

- [`outbox/src/Relay/OutboxRelay.cs`](outbox/src/Relay/OutboxRelay.cs): publishing rows with `FOR UPDATE SKIP LOCKED`, and what a crash after sending means
- [`auth/src/Approvals/Rules.cs`](auth/src/Approvals/Rules.cs): four eyes, limits and organisation checks
- [`auth/src/Bff`](auth/src/Bff): a backend for frontend with PKCE, server-side sessions and token refresh

**Stack:** ASP.NET Core, YARP, Polly, Npgsql, PostgreSQL 17, Keycloak, ElasticMQ (an SQS stand-in), Toxiproxy, OpenTelemetry, Jaeger, xUnit.

## Run one

Needs Docker, `jq` and `openssl`. Run one lab at a time: they share port 8118.

```bash
docker compose -p labs-shared -f _shared/compose.yaml up -d --wait     # Jaeger, http://localhost:8116
(cd outbox && ./make-env.sh)                                           # random local passwords; also for auth
docker compose -p lab-outbox -f outbox/compose.yaml up -d --build --wait
curl -sX POST localhost:8118/steps/relay-dies | jq '.said, .calls[].status'
outbox/smoke.sh                                                        # runs every step and checks each outcome
docker compose -p lab-outbox -f outbox/compose.yaml down
docker compose -p labs-shared -f _shared/compose.yaml down
```

## Tests

```bash
dotnet test auth/src/Lab.sln
outbox/test.sh       # starts a throwaway Postgres and ElasticMQ
overload/test.sh     # starts a throwaway Toxiproxy
```

## What this is, and is not

These are learning labs. I built them to see the behaviour for myself instead of only reading about it. They are not a
framework or a template: services share a solution, faults can be switched on over HTTP, and secrets live in a local `.env`.

## How AI was used

Built in December 2026 with Claude Code, which wrote most of the code and the explanations. I chose the questions and ran
the labs. The work was done in a private notes repository, so the history here starts from the finished version.

## Licence

MIT, see `LICENSE`.
