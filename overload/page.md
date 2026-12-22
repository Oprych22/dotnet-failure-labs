acme's Payments API checks every payment of £100 or more with a Fraud service before it accepts it; smaller payments
skip the check. Clients reach Payments through a gateway that gives each API key its own rate limit. Payments works on
at most 10 requests at a time, and it calls Fraud through one of several resilience pipelines: no limits at all, a
timeout, retries, a circuit breaker, retries and a breaker together, or a bulkhead.

Each step makes Fraud slow, failing or flooded on purpose and shows what each defence does about it, with numbers: how
long the client waited, how many calls Fraud really received, how many the gateway or Payments turned away and how
fast. The faults are real. Toxiproxy holds Fraud's answers on the wire or refuses the connection; Fraud answers 503
when told to fail. Calls carry no token here; a real API would sit behind the gateway of [lab 1](../auth/page.md).

## What you will see

- One slow dependency with no timeout taking all of Payments' capacity, so even payments that never call Fraud are
  refused.
- The same with a 1 second timeout: the slow calls fail fast and Payments stays open.
- Retries getting a payment through two failed calls, and the delays between them.
- A circuit breaker opening after five failures, answering for Fraud in about a millisecond, and closing after a trial
  call.
- Retries at two layers multiplying into 12 calls per payment, and a breaker cutting that to about one.
- A per-key rate limit stopping one noisy client while a quiet client on the same plan gets through.
- A bulkhead keeping Payments' capacity for the payments that do not need Fraud.

## What each part stands for on AWS

| Lab part | Stands for |
|---|---|
| `gateway`: YARP, a token bucket per API key (`X-Api-Key`), plans `standard` (100 tokens, 100 a second) and `trial` (5 tokens, 1 a second), 429 with `Retry-After` | API Gateway REST API with usage plans and API keys (throttle rate and burst, 429), or AWS WAF rate-based rules |
| `payments`: .NET minimal API; capacity 10 requests at once, no queue, 503 `capacity` beyond; Polly pipelines to Fraud | a service on ECS behind a load balancer, which limits itself as this one does; or Lambda with reserved concurrency, which throttles with 429 `TooManyRequestsException` |
| Polly v8 pipelines on the HttpClient to Fraud (`Microsoft.Extensions.Http.Resilience`) | the same code on AWS; for calls to AWS services, the AWS SDKs' own retry modes (standard, adaptive) do this part |
| Toxiproxy 2.12.0 between Payments and Fraud | the network, and AWS Fault Injection Service (FIS) making it slow or broken on purpose |
| `fraud`: scores a payment and counts every call it received | any downstream service: an internal service, a vendor API |
| Jaeger, one trace per step | X-Ray / CloudWatch traces |

Where the lab differs:

- **Toxiproxy stands in for FIS.** FIS has actions that do the same to real resources: `aws:ecs:task-network-latency`
  adds latency to a task's outgoing traffic, `aws:ecs:task-network-blackhole-port` drops traffic on a port, and
  `aws:network:disrupt-connectivity` denies traffic to a subnet. `aws:lambda:invocation-add-delay` and
  `aws:lambda:invocation-error` delay or fail a Lambda function, and `aws:fis:inject-api-throttle-error` and
  `aws:fis:inject-api-unavailable-error` make the AWS API calls of one IAM role fail
  ([FIS actions reference](https://docs.aws.amazon.com/fis/latest/userguide/fis-actions-reference.html), read
  2026-12-05). Toxiproxy acts on the TCP connection: a `latency` toxic holds Fraud's answer, and disabling the proxy
  refuses new connections and closes the open ones.
- **Several pipelines side by side.** A real service has one way to call Fraud. Here the lab-only header `Lab-Pipeline`
  picks [one named HttpClient per pipeline](src/Payments/Pipelines.cs#L30-L34), so the steps can compare them on
  the same running service. Each client has HttpClient's own timeout switched off (it is 100 seconds by default), so the
  pipeline alone sets the limits.
- **Timings are short so steps take seconds.** A 1 second attempt timeout, a 5 second break, a trial plan of 5 tokens.
  The [settings](src/Payments/Pipelines.cs#L15-L24) are the lab's choices; on AWS the sizes come from measured
  latency and load (below).
- **Fraud fails on request.** `POST /lab/faults` on Fraud, reachable only on the lab network, makes it
  [answer 503 to the next n calls, or to every call](src/Fraud/Program.cs#L12-L30). It counts every call it
  receives, the refused ones too, so the lab can show how much work reached it.
- **Toxiproxy can be slow to reset.** Removing a toxic just after the proxy was disabled while it held a call can take
  5 seconds to answer. The `no-timeout` step then takes 5.3 s instead of 0.3 s; nothing else changes.

## The defences, and where each lives

- **Timeout** (in Payments, on the call to Fraud). Stops a slow dependency from holding the caller's permits and
  connections for as long as it likes. The [timeout pipeline](src/Payments/Pipelines.cs#L39-L48) gives each call
  1 second. Misused: no timeout at all (.NET's HttpClient waits 100 seconds by default), or one longer than the
  caller's own, so the work goes on after nobody is waiting for it. Here Payments passes the request's
  [cancellation on to the Fraud call](src/Payments/FraudCheck.cs#L19-L20): a client that gives up stops the
  Fraud call too.
- **Retry with backoff and jitter** (in Payments; also in the client). Gets through a short failure: a dropped
  connection, one overloaded instance. The [retry pipeline](src/Payments/Pipelines.cs#L50-L78) tries up to 3
  more times on a 5xx, 408, 429, a refused connection or an attempt timeout, with waits that grow from about 200 ms and
  are each randomised, all of it inside 5 seconds. Misused: retrying at every layer, so the attempts multiply; retrying
  without backoff, so the retries arrive while the dependency is still down; retrying without jitter, so every client
  retries at the same moment; retrying a call that is not safe to repeat. The fraud check only reads, so it is safe; a
  payment needs the idempotency key of [lab 2](../outbox/page.md).
- **Circuit breaker** (in Payments, per dependency). Stops calling a dependency that is failing, so callers fail in a
  millisecond instead of waiting, and the dependency gets room to recover. The
  [breaker pipeline](src/Payments/Pipelines.cs#L80-L91) opens when half or more of at least 5 calls in 10 seconds
  failed, [stays open 5 seconds](src/Payments/Pipelines.cs#L145-L162), then lets one trial call through. Misused:
  one breaker shared by unrelated calls, so one bad endpoint stops all of them; a threshold so low that normal errors
  open it; a breaker placed outside the retry, so it counts a payment's four attempts as one call.
- **Bulkhead** (in Payments, around one dependency). Stops one dependency from taking all of the caller's capacity: it
  caps how many calls to Fraud run at once. The [bulkhead pipeline](src/Payments/Pipelines.cs#L126-L140) allows 4
  and refuses a fifth at once, with no queue. Misused: sized as large as the service's own capacity, so it never
  fires; or given a long queue, which is waiting under another name.
- **Capacity limit** (in Payments, at the door). Stops the service taking more work than it can do: with 10 requests
  in flight, [the 11th is turned away with 503 `capacity`](src/Payments/Capacity.cs#L38-L45) at once, whatever
  it is for. This is load shedding: answering some requests "no" quickly so the others are answered at all. Misused:
  set from a guess rather than a load test, or with a long queue, so requests wait past their clients' timeouts.
- **Rate limit** (at the gateway, per client). Stops one client from using everyone's share. Each key has
  [its own token bucket](src/Gateway/Plans.cs#L28-L40), and a key with no token gets
  [429 and `Retry-After`](src/Gateway/Program.cs#L45-L53) before the request is passed on. Misused: one limit for
  all clients together, so one noisy client stops everyone; or taken as protection for the service behind it, which it
  is not: a rate limit counts requests, not how much work they make or how slow the dependency is.

Payments [turns every failure into a reason](src/Payments/FraudCheck.cs#L30-L41) (`timeout`, `fraud-error`,
`circuit-open`, `bulkhead-full`, `unreachable`) and [refuses the payment](src/Payments/Program.cs#L36-L40) with
503 and `Retry-After: 1`.

## The steps

### The normal path

Key `acme`, pipeline `timeout`. A £500 payment goes gateway, Payments, Toxiproxy, Fraud and back: 201 `ok`, in a few
milliseconds once the services are warm (177 ms on the first call after start). A £50 payment is
[under the threshold](src/Payments/Program.cs#L27-L30) and never calls Fraud: 201 `not-checked`. Fraud counted 1.
The trace shows the path; the other steps change one thing on it.

:::step healthy
Send a £500 and a £50 payment
Watch for: both payments 201, and Fraud's count 1.
:::

### A slow dependency with no timeout

A 30 second `latency` toxic holds every answer from Fraud. Ten £500 payments go at once with pipeline
[`none`](src/Payments/Pipelines.cs#L36-L37): no timeout, no retry. The scenario reads Payments' in-flight count
until it says 10 (after about 250 ms), then sends a £50 payment, which needs no fraud check at all. It is refused at
the door, 503 `capacity`, in a few milliseconds: the [capacity limit](src/Payments/Capacity.cs#L14-L52) has no
permit left. Then the scenario disables the proxy, which ends the ten held calls: 503 `unreachable`.

Fraud counted 10: the toxic holds the answer, not the request, so Fraud did its work and nobody got the result. Had
Fraud hung instead of answering late, the default HttpClient would have held the ten for its 100 seconds, and every
caller of Payments would have been refused for that long because of one dependency.

:::step no-timeout
Hold Fraud's answers 30 s, with no timeout
Watch for: in flight read 10, the £50 payment 503 capacity in under 500 ms, and the ten £500 payments 503 unreachable.
:::

### The same, with a timeout

The same toxic and burst, pipeline [`timeout`](src/Payments/Pipelines.cs#L39-L48). Each of the ten gives up after
1 second: 503 `timeout`, 1.01 to 1.04 s after it was sent (Polly's `TimeoutRejectedException`,
[turned into the reason](src/Payments/FraudCheck.cs#L36-L36)). In flight then reads 0, and the £50 payment gets
201 in a few milliseconds. The payments that needed Fraud still failed; everything else kept working.

A timeout is chosen from the dependency's measured latency, not from hope: long enough that a healthy call almost never
hits it, short enough that the caller's own deadline is not spent waiting.

:::step timeout
Hold Fraud's answers 30 s, with a 1 s timeout
Watch for: ten 503 timeout, each between 0.9 and 2.5 s, then the £50 payment 201.
:::

### Retries get through a blip

Fraud refuses its next 2 calls. One £500 payment with pipeline [`retry`](src/Payments/Pipelines.cs#L50-L78): the
first try gets 503, Polly waits and retries, gets 503 again, waits and retries, and the third try succeeds. The client
sees one call, 201 `ok`, in 298 to 574 ms. Fraud counted 3. Payments' log under the step's trace id
[has a line per retry](src/Payments/Pipelines.cs#L66-L71), for one run "Retry 1 after 275 ms: 503" and "Retry 2
after 115 ms: 503": the waits grow on average but are randomised, so the second can be shorter than the first.

The retry sits inside a [5 second total timeout](src/Payments/Pipelines.cs#L55-L59) and outside a
[1 second attempt timeout](src/Payments/Pipelines.cs#L73-L77): no attempt waits more than 1 second, and the
whole call no more than 5.

:::step retry
Fail Fraud twice, then pay with retries
Watch for: the payment 201, and Fraud's count 3.
:::

### The breaker opens, sheds and closes

Fraud refuses every call. Six £500 payments, one after another, pipeline
[`breaker`](src/Payments/Pipelines.cs#L80-L91). The first five reach Fraud: 503 `fraud-error` in 1 to 3 ms each.
After the fifth, the breaker has seen 5 calls, all failed: past its
[minimum of 5 and ratio of 0.5](src/Payments/Pipelines.cs#L145-L162), so it opens. The sixth payment never leaves
Payments: 503 `circuit-open` in about a millisecond, and Fraud's count stays 5. `GET /lab/breaker`
[reads the state](src/Payments/Breakers.cs#L17-L25): `open`.

Fraud's fault is cleared. Polly's breaker reads `open` for the whole 5 second break and after it; it goes half-open only
when the next call comes. So the scenario does not poll for half-open, which it would never see: it
[waits out the break and a quarter of a second, then sends](src/Scenario/Steps.cs#L239-L247). That payment is the
trial call: it reaches Fraud, 201 `ok`, and the breaker reads `closed`. Fraud counted 6. The step takes about 5.3 s.

:::step breaker
Fail Fraud, open the breaker, then let it close
Watch for: five 503 fraud-error, the sixth 503 circuit-open in under 100 ms, the breaker read open, then the trial payment 201 and the breaker closed. It takes about 5.3 s.
:::

### Retries at two layers multiply

Fraud refuses every call. The client is naive on purpose: it
[tries each payment up to 3 times, 200 ms apart](src/Scenario/Steps.cs#L284-L302), and ignores `Retry-After`.

Run A: ten £500 payments at once with pipeline `retry`. Each client try makes Payments try Fraud 4 times, so each
payment makes 3 × 4 = 12 calls at Fraud: 120 for 10 payments, every time it was run. All ten still fail, 503
`fraud-error`, after 3.1 to 3.7 s. A dependency that is failing because it is overloaded now gets twelve times the
load.

Fraud's count is reset (still failing). Run B: the same with pipeline
[`standard`](src/Payments/Pipelines.cs#L93-L124): the same retry with a breaker inside it, in the order
`AddStandardResilienceHandler` uses. The breaker counts a call only when it ends, and Fraud refuses in about a
millisecond, so the fifth failure can open the breaker before all ten first attempts have arrived; those that come
after meet the open breaker and never reach Fraud. From then on the breaker answers for Fraud, and the retry
[does not retry an open circuit](src/Payments/Pipelines.cs#L93-L96). That is Polly's default rule, which does not
handle `BrokenCircuitException`, not a setting of the lab's; `PipelineTests` saw it (README "What Polly did"): the
payment fails at once. Fraud counted 10 in most runs and 6, 8 or 9 in some: about one
call per payment instead of 12. The ten fail `circuit-open` in under 0.7 s, and run B ends inside the 5 second break,
so no trial call reaches Fraud.

The order matters. With the retry outside the breaker, a payment's retries meet the open breaker and stop. With the
breaker outside the retry, it would count a payment's four attempts as one call.

`AddStandardResilienceHandler` itself has the same order with other numbers: a rate limiter of 1,000, a 30 s total
timeout, 3 retries from 2 s, a breaker at a 10% failure ratio over at least 100 calls in 30 s, and a 10 s attempt
timeout ([Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/core/resilience/http-resilience), read
2026-12-05). It retries every HTTP method by default, POST included.

:::step retry-storm
Fail Fraud and retry at two layers, without and with a breaker
Watch for: run A's Fraud count 100 or more (120 when nothing is cut short), and run B's between 5 and 40 (usually 10).
:::

### One noisy client

Two keys on the [trial plan](src/Gateway/Plans.cs#L11-L12) (5 tokens, 1 more each second). `noisy-trial` sends 20
£50 payments at once and `quiet-trial` sends 2. Noisy gets 5 × 201 and 15 × 429 with `Retry-After: 1`; quiet gets 2 ×
201, from [its own bucket](src/Gateway/Plans.cs#L28-L40). A refill that landed inside the burst would let a sixth
through, but a key's bucket is made by the burst's first call, so its first refill is a second away: noisy got 5 every
time it was run. The 429s come in 0 to 38 ms, and each body is the gateway's own `{error, plan}`: the gateway
[refuses before it passes a payment on](src/Gateway/Program.cs#L45-L53), so Payments never sees them.

Then [noisy waits and sends one more](src/Scenario/Steps.cs#L304-L329): 201. `Retry-After` is a hint, and here it
is a little early: the token came back 1.10 to 1.14 s after the bucket was made, though the 429 said 1 second. .NET's
partitioned limiter refills its buckets from one timer every 100 ms, so a refill lands up to 0.1 s after the second. A
client that waited exactly 1 second was refused again, so the scenario waits 1.25 s. A real client adds a margin and
some jitter to `Retry-After`, or all the clients told "1 second" come back at the same moment.

:::step rate-limit
Send a burst from one trial key and two payments from another
Watch for: noisy 5 or 6 × 201 and the rest 429 with Retry-After, quiet 2 × 201, and noisy's last payment 201.
:::

### A bulkhead keeps capacity for the rest

Fraud's answers are held 0.5 s. Pipeline [`bulkhead`](src/Payments/Pipelines.cs#L126-L140): seven £500 and three
£50 payments at once, ten in all, which is Payments' capacity, so none is refused at the door. Four £500 payments get
201 after about 0.5 s. The other three are refused 503 `bulkhead-full` in a few milliseconds:
[no Fraud slot was free](src/Payments/FraudCheck.cs#L38-L38). The three £50 payments get 201 in milliseconds.
Fraud counted 4.

In the no-timeout step the slow calls took all ten permits. Here they can hold at most four for the half second
Fraud takes, so the rest are answered in milliseconds. That is load shedding at the call site: work that cannot be done soon is refused early, per dependency. The
capacity limit is load shedding at the door, for the whole service.

:::step bulkhead
Hold Fraud's answers 0.5 s, with a bulkhead of 4
Watch for: four £500 payments 201; three 503 bulkhead-full and the three £50 payments 201, each in under 200 ms; and none refused for capacity.
:::

### Reset

Reset is a lab tool: [Toxiproxy drops every toxic and enables the proxy, the gateway fills its buckets, Payments
waits for in flight 0 and closes both breakers, and Fraud zeroes its count and clears its faults](src/Scenario/Steps.cs#L364-L386).
Then it reads what each part counted. Every other step runs the same clean-up quietly before it starts, so any step can
run alone and in any order.

:::step reset
Reset
Watch for: every call 2xx, Fraud's count 0, both breakers closed, and in flight 0.
:::

## Fallbacks

When Fraud cannot answer, Payments [fails closed](src/Payments/Program.cs#L36-L40): 503, the payment refused, and
`Retry-After: 1`. A payment accepted unchecked cannot be taken back cheaply: the money may be gone before anyone looks.
So "no answer" is treated as "no".

Elsewhere a fallback is often better than an error. The lab does not build one, because for a fraud check it is a
business decision, not a resilience setting:

- **Accept and hold.** Take the payment as `pending`, check it when Fraud is back, and pay or refuse then. The client
  gets an answer; the money waits. This needs a queue and a state the client can read (lab 2).
- **A cached or older answer.** A product page shows yesterday's price; a feed shows what it had. Fine when stale data
  is harmless.
- **A default.** Small payments from known customers pass; others are refused. That is a rule someone in the business
  signs off, with a limit on how much can pass this way.

A fallback must be cheaper and more reliable than the call it replaces, or it fails in the same outage. And it should
be visible: a metric of how often it ran.

## At real scale

**Timeouts that shrink along the chain.** Each hop's timeout must be shorter than its caller's, or a hop goes on
working after the caller has given up. Here the client waits 10 s, Payments' whole retry 5 s, each attempt 1 s. API
Gateway's integration timeout for REST APIs is 50 ms to 29 seconds; for Regional and private APIs it can be raised
above 29 seconds, "but this might require a reduction in your Region-level throttle quota for your account"
([REST API quotas](https://docs.aws.amazon.com/apigateway/latest/developerguide/api-gateway-execution-service-limits-table.html),
read 2026-12-05). Better than fixed numbers at every hop is a deadline passed on: the caller sends how much time is
left, and each hop gives up when it has run out, instead of starting work nobody will wait for. The lab does the
smallest part of that: Payments cancels its Fraud call when the client goes away.

**Retry budgets.** Retry at one layer, not all of them. The Amazon Builders' Library article
[Timeouts, retries, and backoff with jitter](https://builder.aws.com/content/3EumjoZascWd1oZiEgL8ORlv3qE/timeouts-retries-and-backoff-with-jitter)
(read 2026-12-05) works the multiplication through to "243x" the load on a database at the bottom of a five-layer
stack, and its rule is to "retry at a single point in the stack". It also limits retries locally with a token bucket.
The AWS SDKs do that: standard mode (the default) keeps a retry quota of 500 tokens per client; a retry after a
transient error costs 14, a retry after throttling 5; a successful retry gives its cost back and a first-time success
gives 1 back. When the quota is empty the SDK returns the error at once instead of retrying. The default is 3 attempts
(2 retries; 4 attempts for DynamoDB), with full jitter: a random wait up to 50 ms × 2^retry after a transient error,
up to 1,000 ms × 2^retry after throttling, never over 20 seconds. Adaptive mode adds a client-side rate limiter that
can delay the first attempt too; AWS recommends it only for a client that calls one resource and is throttled often,
not as a default. These figures are the updated retry behaviour of 2026, which the page says needs
`AWS_NEW_RETRIES_2026=true` until it becomes the default; without it the SDKs keep their older timings and costs
([Retry behavior](https://docs.aws.amazon.com/sdkref/latest/guide/feature-retry-behavior.html), read 2026-12-05).

**Jitter.** Without it, every client that failed at the same moment retries at the same moment, and the dependency
gets the outage's load again in one spike. The SDKs use full jitter (a random wait between 0 and the backoff); Polly's
`UseJitter` here randomises each wait around its exponential value. `Retry-After` needs the same treatment, as the
rate-limit step shows.

**API Gateway throttling.** By default an account gets 10,000 requests a second per Region across its REST, HTTP and
WebSocket APIs, with a burst of 5,000 (a token bucket; 2,500 and 1,250 in some newer Regions, London not among them).
The rate can be raised; the burst is set by AWS
([API Gateway quotas](https://docs.aws.amazon.com/apigateway/latest/developerguide/limits.html), read 2026-12-05).
Limits apply in this order: per client or per method in a usage plan, per method on a stage, the account, then the
Region. A throttled client gets `429 Too Many Requests`. AWS calls throttles and quotas best-effort targets, and says
not to rely on usage plans to control costs or block access: use AWS Budgets and AWS WAF for that, and IAM, a Lambda
authorizer or Cognito, not API keys, to decide who may call
([throttling](https://docs.aws.amazon.com/apigateway/latest/developerguide/api-gateway-request-throttling.html),
[usage plans](https://docs.aws.amazon.com/apigateway/latest/developerguide/api-gateway-api-usage-plans.html), read
2026-12-05). At 30 million payments a day, about 350 a second on average, one API is far inside the account default,
but that default is shared by every API in the account and Region.

**Lambda reserved concurrency.** Reserved concurrency is Lambda's capacity limit and bulkhead in one: it guarantees a
function that much of the account's concurrency and caps it there. Past it, Lambda throttles: `Invoke` answers 429
`TooManyRequestsException`, with the reason `ReservedFunctionConcurrentInvocationLimitExceeded`. An account has 1,000
concurrent executions per Region by default, of which 100 always stay unreserved; reserved concurrency costs nothing,
and setting it to 0 stops a function on purpose
([concurrency](https://docs.aws.amazon.com/lambda/latest/dg/lambda-concurrency.html),
[reserved concurrency](https://docs.aws.amazon.com/lambda/latest/dg/configuration-concurrency.html),
[Invoke](https://docs.aws.amazon.com/lambda/latest/api/API_Invoke.html), read 2026-12-05). A Fraud function with
reserved concurrency 50 cannot be pushed past 50 by Payments, and cannot starve the account's other functions.

**Load shedding by priority.** The capacity limit here refuses whatever comes eleventh. A real service chooses: the
Builders' Library article
[Using load shedding to avoid overload](https://builder.aws.com/content/3Eun1EEyX6p2e3VYNyRLSJzLuMV/using-load-shedding-to-avoid-overload)
(read 2026-12-05) sheds a crawler's requests before a person's, makes the refusal as cheap as possible, drops work
whose caller has already timed out, and keeps refused requests out of the latency figures, where their fast answers
would make the service look better than it is. For payments that might mean shedding reports and exports before
payments, and batch uploads before a person at a till.

**Cell-based isolation.** A bulkhead at the scale of the whole system: run several complete copies of the service
(cells), each with its own Fraud, and route each customer to one by a partition key. A failure, a bad deploy or a
"poison pill" request then reaches only that cell's customers: with 10 cells, a failure in one leaves 90% of requests
untouched. The router in front is kept as thin as possible
([Reducing the scope of impact with cell-based architecture](https://docs.aws.amazon.com/wellarchitected/latest/reducing-scope-of-impact-with-cell-based-architecture/what-is-a-cell-based-architecture.html),
read 2026-12-05).

**A service mesh** would move the retries, timeouts and outlier detection (a breaker per instance) out of the code and
into a sidecar proxy such as Envoy. The rules are the same; the code links would point at configuration instead.

## What it costs on AWS

Read 2026-12-05, US dollars. The API Gateway request rates for London are from the AWS Price List file for
[API Gateway in EU (London)](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonApiGateway/current/eu-west-2/index.json)
(published 2026-11-23). The free tier and the N. Virginia example rate are from the
[API Gateway pricing page](https://aws.amazon.com/api-gateway/pricing/), FIS prices from the
[FIS pricing page](https://aws.amazon.com/fis/pricing/), and quotas from the pages linked above.

| Item | Rate or limit read |
|---|---|
| REST API requests, London | $3.50 per million for the first 333 million a month, $3.33 for the next 667 million, $2.83 for the next 19 billion, $1.80 above 20 billion |
| REST API requests, N. Virginia | $3.50 per million in the first tier (the pricing page's example) |
| HTTP API requests, London | $1.16 per million for the first 300 million a month, $1.04 above; but HTTP APIs have no API keys, usage plans or per-client rate limits |
| Free tier | 1 million REST API calls a month for 12 months, new customers only |
| Usage plans and API keys | no charge named on the pricing page; 300 usage plans per account per Region (can be raised), 10,000 API keys (cannot) |
| Lambda reserved concurrency | no charge |
| FIS | $0.10 per action-minute in every Region but GovCloud ($0.12): a minute of one action running, rounded to the nearest minute, whatever the action or the number of targets; $0.10 more per action-minute for each extra target account |

The sums, in London, for 30 million payments a day through a REST API, one request each:

- **A month (30 days):** 900 million requests. 333 million × $3.50 = $1,165.50, and 567 million × $3.33 =
  $1,888.11: **$3,053.61** a month.
- **A year:** twelve such months, **$36,643.32**. The tiers reset each month, so this volume never reaches the
  cheaper ones.
- **As an HTTP API instead:** 300 million × $1.16 + 600 million × $1.04 = **$972** a month, about a third of the
  price, but without the per-key limits this lab's gateway is about. Per-client limits would then have to live
  elsewhere: AWS WAF rate-based rules, or the service itself.
- **A retry storm costs load more than money.** If Fraud is down for 10 minutes and every client retries each payment
  twice, the gateway takes about 208,000 payments × 2 = 417,000 extra requests: about $1.46 at the London rates. The
  cost that matters is the load on a dependency that is already failing. The pricing page counts "API calls received"
  and does not say whether throttled (429) requests are billed.
- **Testing it with FIS:** a game day that adds latency to the Fraud tasks for 10 minutes, then cuts them off for 10,
  then fails a Lambda function for 10, one after another, is 30 action-minutes: **$3.00**. Run at the same time, the
  three are still 30 action-minutes.

## Further

- [Lab 1: Auth and identity](../auth/page.md): the gateway this API would sit behind
- [Lab 2: Outbox and idempotency](../outbox/page.md): what makes a retried payment safe
