# How a lab is laid out

Each lab folder holds a `page.md` (the explanation, with `:::step` blocks), a `compose.yaml`, the code in `src/` and a
`smoke.sh` that runs every step and checks the outcome. `_shared/` is the Jaeger stack that every lab sends traces to.

## The scenario contract

Every lab has one scenario service. It runs the steps and tells the page what happened.

| Call | Answer |
| --- | --- |
| `POST /steps/<id>` | `{said, calls, trace_id, code}` (below) |
| `GET /ready` | 200 when the lab is ready for a step; used by the lab's compose healthcheck |
| `GET /last-step` | `{"at": "<ISO time>"}`, or `{"at": null}` if no step has run |

`POST /steps/<id>` answers:

- `said`: what happened, in one or two plain sentences.
- `calls`: a list of `{from, to, method, path, status, request, response, jwt}`, in the order they happened.
  `jwt` is the token the call carried, or null. Lab tokens may be shown. Passwords and client secrets never.
- `trace_id`: the OpenTelemetry trace id (32 hex digits). Its spans are in Jaeger.
- `code`: a list of `path#Lfirst-Llast` strings inside `src/` that the step ran.

## Ports

Nothing else is published on the host.

| Port | What | Bound to |
| --- | --- | --- |
| 8116 | Jaeger UI and query API (`/api/traces/<id>`) | localhost |
| 8117 | the running lab's console (lab 1: Keycloak; lab 2: none; lab 3: none) | localhost |
| 8118 | the running lab's scenario service | 127.0.0.1 |

OTLP (4317, 4318) and every service-to-service port stay on the `labs` network.

## Shared Jaeger

`_shared/compose.yaml` runs Jaeger v2 as the compose project `labs-shared`, in memory, 256 MB, at most 20000
traces (`_shared/jaeger.yaml`). It is pinned to 2.20.0, the last release with the v1 HTTP API (`/api/traces/<id>`). Start it
before a lab:

```
docker compose -p labs-shared -f _shared/compose.yaml up -d --wait
```

## Secrets

Passwords and client secrets live only in `<lab>/.env`, which is git-ignored. Compose passes them with
`env_file: .env` to the parts that need them all (Keycloak, Postgres), and one by name to an app service
(`DB_PASSWORD: ${PAYMENTS_DB_PASSWORD:?run make-env.sh}`). Nothing tracked by git, and no page or step result, contains one.
