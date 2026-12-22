acme pays its suppliers through one bank. A client posts a payment to the Payments API; the money moves when the bank
has recorded a transfer. Between the two sit a database, a relay, a queue and a sender, and every hop can fail or
happen twice: the client retries, the relay sends again, the queue delivers again, the bank answers too late. The aim
is that the bank moves the money once, whatever repeats.

Each step makes one of those failures happen on purpose and shows the three places that must agree afterwards: the
payment at the API, the messages on the queues, the transfers at the bank. Calls carry no token here; a real API would
sit behind the gateway of [lab 1](../auth/page.md).

## What you will see

- Why "save, then publish" loses payments, and how an outbox row written in the same transaction stops that.
- The API taking payments while the queue is down, and the outbox catching up afterwards.
- An idempotency key turning a client's retry into a replay of the first answer, and refusing a second request that is
  still running or a different request under the same key.
- A message sent twice by the relay and delivered twice by the queue, and which line stops each from paying twice.
- What happens without the key at the bank: the money moves twice.
- A message that can never succeed going to the dead-letter queue after three receives.

## What each part stands for on AWS

| Lab part | Stands for |
|---|---|
| `api`: Payments API (.NET minimal API); the payment, its outbox row and the idempotency key in one Postgres transaction | API Gateway with Lambda or ECS, and Aurora PostgreSQL; idempotency as a table beside the data, or as Powertools for AWS Lambda does it (a DynamoDB table) |
| `relay`: a background poller of the outbox table, every 500 ms | a worker on ECS or a scheduled Lambda; at scale, change data capture (below) |
| ElasticMQ 1.7.1: queue `payments` (standard) with redrive to `payments-dlq` | Amazon SQS standard queue, redrive policy, dead-letter queue |
| `sender`: the bank adapter, one message at a time, with an inbox table | a worker on ECS, or Lambda with an SQS event source |
| `bank`: a fake bank that records transfers and honours `Idempotency-Key` | the bank's payment API, outside AWS |
| Postgres 17, a schema and a role each for api, sender and bank | Aurora PostgreSQL (the bank's database would not be yours) |
| Jaeger, one trace per step across the queue | X-Ray / CloudWatch traces, the trace carried in SQS's `AWSTraceHeader` |

The services use the real AWS SDK for .NET (`AWSSDK.SQS`) against ElasticMQ, which speaks the SQS API, so the queue
code reads as it would on AWS. Where the lab differs:

- **Timings are short so steps take seconds.** The visibility timeout is
  5 seconds (`elasticmq/elasticmq.conf`); SQS's default is 30 seconds and its maximum 12 hours. Three
  receives before the dead-letter queue is this lab's choice: on SQS you set `maxReceiveCount`.
- **The move to the dead-letter queue.** ElasticMQ moves the message on the first receive attempt after the third
  receive, and that attempt returns nothing. The sender polls all the time, so it happens within a second. The SQS guide
  says only that a message moves once it has been received `maxReceiveCount` times; do not build on the exact moment.
- **Faults are lab switches.** Each service has `POST /lab/faults`, reachable only on the lab network, set by the step
  and cleared after it whatever happens. Each fault makes the real thing happen: a dead address, a sleep, a throw
  before a commit. None returns a pretend error.
- **The payment never reads `paid`.** The API knows `accepted` and `sent` (the relay published it). Whether the bank
  paid is read from the bank, as the scenario does; nothing writes back to the API.

The trace crosses the queue the way SQS carries `AWSTraceHeader`. The API saves the current `traceparent`
[in the outbox row](src/Api/Payments.cs#L103-L111), the relay
[makes it the parent of its send](src/Relay/OutboxRelay.cs#L59-L59) and
[puts its own in the message attributes](src/Relay/OutboxRelay.cs#L98-L110), and the sender
[continues from that](src/Sender/BankAdapter.cs#L69-L75). So one trace id finds the log lines of all four
services. With Lambda as the consumer, X-Ray does that last part for you; any other consumer reads the attribute
itself, as this one does.

## The parts, and what each one repeats

- **The API** may get the same payment twice: a client retrying after a timeout, or two retries at once. It
  [needs an `Idempotency-Key`](src/Api/Program.cs#L24-L26), hashes the body, and
  [claims the key](src/Api/Idempotency.cs#L27-L72) in its own short transaction: a new key is stored
  `in_progress`; a finished one is answered from what was stored; one still running gets 409; one used for another
  body gets 422. The payment, its outbox row and the key marked `done` are then
  [one transaction](src/Api/Payments.cs#L92-L130). If that fails, it
  [releases the key](src/Api/Program.cs#L70-L75) so a retry can run. A bad body is
  [refused before the key is stored](src/Api/Program.cs#L27-L28), for the same reason.
- **The relay** may send a row twice: it sends, then marks the row, and anything between the two leaves the row to be
  sent again. It takes up to 10 unsent rows [`FOR UPDATE SKIP LOCKED`](src/Relay/OutboxRelay.cs#L48-L51), so a
  second relay running at the same time skips the rows the first holds (a test runs two relays over 20 rows: 20
  sends). It sends each, [marks it and the payment `sent`](src/Relay/OutboxRelay.cs#L80-L89), and
  [commits once for the batch](src/Relay/OutboxRelay.cs#L94-L95).
- **The queue** may deliver a message more than once. SQS standard is at least once, and a message not deleted within
  the visibility timeout is shown again.
- **The sender** [receives one message at a time](src/Sender/BankAdapter.cs#L57-L64). Its
  [inbox](src/Sender/Inbox.cs#L42-L56) holds the payments already paid: a message for one of them is
  [logged as a duplicate and deleted](src/Sender/BankAdapter.cs#L82-L86) without calling the bank. Otherwise it
  calls the bank and, [only on success, adds to the inbox and deletes the message](src/Sender/BankAdapter.cs#L89-L95).
  It sends the payment id as the bank's [`Idempotency-Key`](src/Sender/BankAdapter.cs#L128-L128) and waits
  [2 seconds](src/Sender/BankAdapter.cs#L130-L131). A timeout or an error leaves the message on the queue.
- **The bank** may get the same transfer twice. A key it has seen
  [answers with the first transfer and `replayed: true`](src/Bank/Transfers.cs#L41-L67); a unique index on the
  key decides a race between two calls.
- **The scenario** plays the client and reads the three places. Every step but reset
  [first runs the same clean-up quietly](src/Scenario/Steps.cs#L66-L76) (not in its calls, not in its trace), so
  any step can run alone and in any order. Its waits [read every 250 ms](src/Scenario/Steps.cs#L432-L450), keep
  only the last read in the calls, and give up after 20 seconds (45 for poison), saying what they waited for and what
  they saw.

## The steps

### The naive way: save, then publish

The obvious code saves the payment, commits, then sends a message to the queue: two systems, two writes, no
transaction across them. The step [saves and commits](src/Api/DualWrite.cs#L15-L16), then
[publishes](src/Api/DualWrite.cs#L19-L24) with `publishFails` on: the SQS client points at
[an address where nothing listens](src/Common/Sqs.cs#L11-L12), with no retries. The connection is really
refused, and the API answers 500 "saved the payment, could not publish it: Connection refused (elasticmq:1)". The
payment is saved as `accepted`, the queue is empty and nothing will ever send it. The client sees a failure for a
payment that exists; if it retries, it makes a second one.

The other order fails too: publish first, then the insert fails, and the bank is asked to pay a payment the API has
no record of.

:::step dual-write
Save, then publish, with the queue unreachable
Watch for: the dual-write call 500, one saved payment for the payee, and no transfer at the bank.
:::

### The outbox

The API writes the payment and a row in `api.outbox` [in one transaction](src/Api/Payments.cs#L92-L130): both or
neither. Publishing is now someone else's job. The relay [polls the table](src/Relay/OutboxRelay.cs#L40-L96),
sends each unsent row to SQS and marks it. The sender
[receives it and calls the bank](src/Sender/BankAdapter.cs#L50-L103).

The step's `said` shows that the payment and the row carry the same `created_at`: both take `now()`, the start of
their transaction. It shows how long the row waited for the relay (0.1 to 0.5 seconds when run here; the relay polls every 500 ms), and the status
the API reads at the end, `sent`; the 201 itself says `accepted`. The trace holds the API's inserts, the relay's send,
and the sender's receive and bank call.

:::step outbox
Pay through the outbox
Watch for: 201, the sender's deliveries [paid], and one transfer at the bank.
:::

### The queue is down, the API is not

`queueDown: 4` points the relay at the dead address for 4 seconds, counted
[from the first poll that sees it](src/Relay/OutboxRelay.cs#L124-L145). The API never talks to the queue, so it
still answers 201 at once (in 3 ms when run here). The relay
[fails each poll and rolls back](src/Relay/OutboxRelay.cs#L64-L70): its log shows "Could not publish ...
Connection refused (elasticmq:1)" every 500 ms, each line with the step's trace id. The row waits. When the queue is
back, the next poll sends it, about 4.1 to 4.5 seconds after it was written.

The outbox turns "the queue is down" from an error the client sees into a delay. The number of unsent rows, and the
age of the oldest, is the metric to alarm on.

:::step queue-down
Take the queue away for 4 seconds
Watch for: 201, the outbox row published 3 s or more after it was written, and one transfer.
:::

### The answer was lost

`answerLost` makes the API [wait 3 seconds after its commit](src/Api/Program.cs#L76-L81) before answering. The
client gives up at 1.5 seconds: status 0. It cannot know whether the payment exists, so it retries with the same key.
The key is `done`, so the API [answers with what it stored](src/Api/Program.cs#L34-L37): 201, the same payment
id, and `Idempotent-Replayed: true`. One payment.

Then the same key with 260 instead of 250: the [body's hash differs](src/Api/Idempotency.cs#L57-L57), so 422.
The hash is taken of [the parsed body written out the same way every time](src/Api/Payments.cs#L19-L22), not of
the client's bytes: `250` and `250.00`, `gbp` and `GBP`, and any order of the fields hash the same. That is
deliberate: a client that resends the same payment formatted differently is not sending a different payment.

:::step client-retry
Lose the API's answer, then retry
Watch for: the first call 0, the retry 201 with Idempotent-Replayed true and the saved payment's id, the other body 422, and one payment.
:::

### Two retries at once

A client that times out and retries while its first request is still running sends two at once. `holdBeforeCommit`
makes the API [wait 3 seconds](src/Api/Program.cs#L47-L52) after storing the key `in_progress`, before the
payment transaction. The scenario sends the first call, reads the key until it
[says `in_progress`](src/Api/LabRoutes.cs#L40-L48), then sends the second:
[409 "a request with this key is in progress"](src/Api/Program.cs#L38-L40), at once. The first answers 201 after
3 seconds. The calls are listed in the order the answers came, so the 409 comes first. One payment.

The database decides: the claim is
[`INSERT ... ON CONFLICT (key) DO NOTHING`](src/Api/Idempotency.cs#L32-L40), so of two requests only one
inserts. A 409 tells the client to try again shortly, when the stored answer will be there.

The claim has a lease. If an API dies after storing the key and before its transaction, the key would stay
`in_progress` for ever and every retry would get 409. So a key older than
[30 seconds](src/Api/Idempotency.cs#L23-L25) is
[taken over by the next request with the same body](src/Api/Idempotency.cs#L60-L69), with a new claim id; the
slow first owner can then neither finish nor release it. 30 seconds is a choice: longer than any request should
take. The step does not wait for it; a test does.

:::step racing-retries
Send the same payment twice at once
Watch for: the key read in_progress, the second call 409, then the first 201, and one payment.
:::

### The relay dies after sending

`dieAfterSend: 1`: the relay sends the message, then
[throws before marking the row](src/Relay/OutboxRelay.cs#L72-L78), and its transaction rolls back. To the
database nothing happened, so the next poll sends the row again: two separate messages for one payment (each with
receive count 1, as each is new to SQS). This is the outbox's one gap, and it cannot be closed: no transaction covers
both the database and the queue. The outbox is at least once.

The sender pays on the first message and puts the payment in its inbox. The second finds it there: `duplicate`,
deleted, no bank call. One transfer. The relay marked the row about 0.9 seconds after it was written when run here.

The sender [takes one message at a time](src/Sender/BankAdapter.cs#L57-L64), so the first copy is paid and in
the inbox before the second is read: here the inbox catches it, not the bank's key. With parallel consumers (more
copies of the sender, or Lambda batches), both copies can
[pass the inbox check](src/Sender/BankAdapter.cs#L82-L82) before either has
[added to it](src/Sender/BankAdapter.cs#L93-L93), and both call the bank. Then only the bank's key stops the
second payment.

The same duplicate happens without a fault. A
[failed send rolls back the whole batch](src/Relay/OutboxRelay.cs#L64-L70), so rows sent earlier in that batch go
out again on the next poll. That is deliberate: simpler than committing row by row, and the inbox absorbs it.

:::step relay-dies
Kill the relay between send and mark
Watch for: the sender's deliveries [paid, duplicate] and one transfer.
:::

### Too slow, without a key

`slow: 1` makes the bank
[record and commit the transfer, then answer after 3 seconds](src/Bank/Program.cs#L35-L39). The sender gave up
at 2 seconds, [`bank-timeout`](src/Sender/BankAdapter.cs#L151-L155), and left the message. 5 seconds after the
receive, SQS shows it again (receive count 2), and the sender calls again. `noIdempotencyKey` turns off
[the header](src/Sender/BankAdapter.cs#L128-L128), so the bank has nothing to match: it records a second
transfer. The money moved twice.

The inbox could not help. It records only what the sender knows was paid, and the sender never heard. A timeout means
"I do not know", not "it failed". Only the side that did the work can tell a repeat apart.

The sender's deliveries are about 3 seconds apart as it records them, not 5: it records the first after its 2-second
wait.

:::step bank-slow-no-key
Make the bank slow, and call it without a key
Watch for: deliveries starting bank-timeout and ending paid, and 2 transfers: the money moved twice. It takes about 5.5 s.
:::

### Too slow, with a key

The same, with the header on. The second call carries the same key; the bank's
[insert finds the key taken](src/Bank/Transfers.cs#L45-L49) and
[answers with the first transfer](src/Bank/Program.cs#L28-L32), `replayed: true`. The sender counts that
[as a success](src/Sender/BankAdapter.cs#L141-L149) (outcome `replayed`), fills its inbox and deletes the
message. One transfer.

This is why the key is the payment id, not something made per call: every retry, from any copy of the message, sends
the same one.

:::step bank-slow
Make the bank slow, and call it with a key
Watch for: deliveries [bank-timeout, replayed] and one transfer. It takes about 5.5 s.
:::

### A message that never succeeds

`failPayee: Broken Ltd` makes the bank [answer 500](src/Bank/Program.cs#L19-L24) for that payee, every time.
Each delivery is [`bank-error`](src/Sender/BankAdapter.cs#L136-L140), the message is left, and 5 seconds later it
is back. The sender [records the receive count](src/Sender/BankAdapter.cs#L69) SQS gives it: 1, 2, 3. On
the next receive ElasticMQ moves it to `payments-dlq`, as
the queue's redrive setting in `elasticmq/elasticmq.conf` says. The step waits until `payments` is empty
and the dead-letter queue holds one message.

Without a dead-letter queue the message would come back every visibility timeout until its retention ran out (4 days
by default on SQS, at most 14), a bank call each time. The bank has no transfer; the API still reads `sent`, because
the relay did publish it. On AWS: an alarm on the dead-letter queue's depth, a person who reads the message, a fix,
and a redrive back to the source queue. Here the fix would be at the bank, and the redriven message would then pay
once.

:::step poison
Send a payment the bank always refuses
Watch for: three bank-error deliveries with receive counts 1, 2, 3, the DLQ holding 1, and payments 0 visible and 0 in flight. It takes about 16 s.
:::

### Reset

Reset is a lab tool: [api, sender and bank empty their tables and clear their faults, the relay clears its faults,
and both queues are purged](src/Scenario/Steps.cs#L374-L405). Then it reads every step's payee and both queues.

:::step reset
Reset
Watch for: every call 2xx, every step's payee with no payment, and both queues 0 visible and 0 in flight.
:::

## Where idempotency lives

| The repeat | Who stops it | Without it |
|---|---|---|
| A client retries after a lost answer | the API's key, `done`: the stored answer | a second payment, a second transfer |
| A retry arrives while the first is running | the API's key, `in_progress`: 409 | two payments |
| The same key with a different body | the API's stored hash: 422 | the client is told its new payment exists when it does not |
| The relay sends a row again (it died before marking, or a batch rolled back) | the sender's inbox; with parallel consumers, the bank's key | a bank call for every resend |
| SQS shows a message again after the bank answered too late | the bank's key | a second transfer: the money moved twice |
| A message that always fails | the dead-letter queue after 3 receives | a bank call every visibility timeout until retention ends |

Each guard sits where the repeat can be recognised. The API knows its clients' keys. The sender knows what it has
paid. Only the bank knows what it did when nobody heard the answer, so the bank's key is the one that holds when the
others are bypassed. The inbox saves calls; the bank's key saves money.

## At real scale

**Change data capture instead of polling.** At 30 million payments a day (about 350 a second on average), a poller
runs a query every half second on a table that grows by that much. Change data capture reads the database's log
instead: AWS DMS takes ongoing changes from Aurora PostgreSQL through logical replication, and its targets include
Kinesis Data Streams and Kafka (MSK), not SQS; Debezium does the same as a connector on MSK Connect. With DynamoDB as
the store, its stream is the outbox, and EventBridge Pipes takes a DynamoDB stream, Kinesis or MSK as a source. Either
way, delete or partition published outbox rows. A log reader resends after a restart too, so the inbox and the bank's
key stay.

**SQS standard is at least once.** The visibility timeout stops two consumers taking the same message at the same
time, but the SQS guide says it does not guarantee a single delivery. FIFO queues drop a duplicate send within a
5-minute deduplication interval (a `MessageDeduplicationId`, or a SHA-256 of the body). That covers the relay's resend
only if it comes within 5 minutes, and nothing on the consumer side: a bank that answers too late is still a
redelivery. FIFO also limits throughput: 300 transactions a second per API action per partition (3,000 messages in
batches of 10), or in high-throughput mode up to 4,500 a second in London (45,000 messages batched). Order holds
within a message group, so parallel work needs many groups.

**Lambda as the sender.** Lambda polls the queue and invokes the function with a batch, up to 10 messages by default.
If the function fails, the whole batch is shown again, including the messages it had paid. Turn on
`ReportBatchItemFailures` and return the failed message ids in `batchItemFailures`, so only those come back. AWS says
event source mappings process each event at least once and asks for idempotent functions: the inbox and the bank's
key again. A batch is parallel consumers in one process: two copies of one payment in a batch both pass the inbox
check unless the code handles them in turn.

**The idempotency table.** The lab keeps every key until reset; at 30 million a day the API's keys need an expiry.
Powertools for AWS Lambda keeps its records in DynamoDB with statuses `INPROGRESS`, `COMPLETED` and `EXPIRED`, a TTL
attribute `expiration`, and a default window of one hour, after which the same key is a new request. Pick the window
from the clients' retry policy, not from storage cost. Its in-progress records expire with the Lambda's remaining
time: the same idea as this lab's 30-second lease. A concurrent duplicate raises
`IdempotencyAlreadyInProgressException` (this lab's 409), a changed payload checked with `PayloadValidationJMESPath`
raises `IdempotencyValidationException` (the 422), and an exception in the function deletes the record (the lab's
release). The inbox needs an expiry too, longer than the queue's retention.

**Dead letters.** Alarm on the dead-letter queue's depth: it should be 0. Set its retention longer than the source
queue's: on a standard queue a message keeps its original enqueue time when it moves. Redrive sends messages back to
the source queue once the cause is fixed. On a standard queue with `maxReceiveCount` above 3, SQS moves a message that
has been received 3 or more times without a delete to the back of the queue
([SQS developer guide, dead-letter queues](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-dead-letter-queues.html), read 2026-12-04).

**The lease and the timeouts.** The API's lease must outlast its slowest request, or a slow request and its takeover
both run. The sender's visibility timeout must outlast the bank call and the inbox write, or SQS shows the message
again while the first try is still going: the 2-second bank timeout inside a 5-second visibility timeout is that rule.
SQS lets a consumer extend a message's timeout (`ChangeMessageVisibility`), up to 12 hours from the first receive.

**Parallel consumers.** One sender taking one message at a time keeps up with 350 a second only if each bank call
takes under 3 ms. At scale there are many consumers, so two copies of a payment can be in flight together, and the
bank's key is what makes that safe. A bank that takes no key is a risk to name in the design: then a lost answer has
to be settled by asking the bank what it did (a status query by payment reference) before calling again.

## What it costs on AWS

Read 2026-12-04, US dollars. The SQS request rates are from the AWS Price List files for SQS in
[EU (London)](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AWSQueueService/current/eu-west-2/index.json)
and [US East (N. Virginia)](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AWSQueueService/current/us-east-1/index.json)
(published 2026-11-25). The [SQS pricing page](https://aws.amazon.com/sqs/pricing/) gives the free tier and how
requests are counted; its rate table did not render when read. The Lambda rates are from the
[Lambda pricing page](https://aws.amazon.com/lambda/pricing/)'s examples, which name US East (N. Virginia).

| Item | Rate read |
|---|---|
| SQS free tier | 1 million requests a month, across Regions |
| SQS standard, London | $0.40 per million requests for the first 100 billion a month, $0.35 for the next 100 billion, then $0.32 |
| SQS standard, N. Virginia | $0.40, $0.30, then $0.24 on the same tiers |
| SQS FIFO, London | $0.50 per million for the first 100 billion a month |
| How SQS counts | every action is a request; a request carries 1 to 10 messages; each 64 KB of payload is billed as one request |
| Data transfer | none for sending and receiving within one Region |
| Lambda | $0.20 per million requests, $0.0000166667 per GB-second (x86); 1 million requests and 400,000 GB-seconds free a month |

The sums, in London, for 30 million payments a day. A payment message here is a few hundred bytes with its
attributes, well under 64 KB, so each call is one request.

- **Requests per payment, one message at a time:** the relay's `SendMessage`, the sender's `ReceiveMessage`, its
  `DeleteMessage`: 3.
- **A day:** 30 million × 3 = 90 million requests, $36.
- **A month (30 days):** 2.7 billion requests, less 1 million free: 2,699 million × $0.40 = **$1,079.60**, far below
  the 100-billion tier.
- **A year (365 days):** 32.85 billion requests, less 12 million free: 32,838 million × $0.40 = **$13,135.20**.
- **In batches of 10** (`SendMessageBatch`, a receive of 10, `DeleteMessageBatch`; ten small messages are still under
  64 KB): 0.3 requests per payment. A month: 270 million less 1 million free, **$107.60**; a year: 3,285 million less
  12 million free, **$1,309.20**. Batching is the cost decision on this page, and the relay already takes 10 rows a
  poll.
- **Empty receives:** a long poll waits up to 20 seconds, so one idle consumer makes at most 3 receives a minute,
  about 130,000 in 30 days: 5 cents. This lab's sender waits 1 second: about 2.6 million a month, $1.04 per copy. At
  350 payments a second the queue is seldom empty.
- **Retries** add a receive each: a message that goes to the dead-letter queue after 3 receives costs a few requests
  more than one that pays first time, and a duplicate from the relay costs a send, a receive and a delete.
- **FIFO instead:** 2,699 million × $0.50 = **$1,349.50** a month unbatched, a quarter more, for deduplication that
  covers only the relay's resend within 5 minutes.
- **Lambda as the sender**, batches of 10: 3 million invocations a day, 90 million a month, less 1 million free:
  89 × $0.20 = **$17.80** a month in requests, at the N. Virginia rate. The duration charge depends on how long the
  bank takes to answer, and Lambda bills the wait; it is not priced here. The Lambda page does not say whether the
  event source's own receives appear on the SQS bill; the SQS page says every action is a request.

## Further

- [Lab 1: Auth and identity](../auth/page.md): the gateway this API would sit behind
