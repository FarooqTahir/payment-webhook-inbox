# Payment Webhook Inbox

[![CI](https://github.com/FarooqTahir/payment-webhook-inbox/actions/workflows/ci.yml/badge.svg)](https://github.com/FarooqTahir/payment-webhook-inbox/actions/workflows/ci.yml)

A webhook receiver for Stripe and Razorpay that stays correct when providers deliver events twice, out of order or not at all. It verifies signatures, stores each event once, processes it in the background with retries and a dead-letter queue, and builds payment state that does not depend on arrival order. A sweep asks the provider about payments that look stuck.

![Dashboard after running every simulator scenario](docs/dashboard.png)

## The problem

Stripe can send the same event more than once and does not promise the order events arrive in. Razorpay retries in the same way. Handlers written for the happy path create duplicate orders, send two receipts, or mark a paid invoice as failed because a stale event arrived last. And when a provider never delivers an event at all, no retry on your side will bring it back.

## How it works

```mermaid
flowchart LR
    P[Stripe or Razorpay] -- webhook --> R[Receiver]
    R -- "bad signature: 400" --> P
    R -- "store once by event ID, then 200" --> I[(Inbox)]
    I --> W[Background processor]
    W -- "retry with backoff" --> I
    W -- "after max attempts" --> D[Dead letter]
    D -- replay --> I
    W --> L[Payment ledger]
    S[Sweep] -- "stuck payment?" --> API[Provider API]
    API --> L
```

1. **Receive.** Check the `Stripe-Signature` or `X-Razorpay-Signature` header against the raw body. Reject anything that does not match, and Stripe signatures older than five minutes.
2. **Store once.** Write the raw event under its provider event ID. A repeat gets `200 {"status":"duplicate"}` and nothing else happens.
3. **Process in the background.** Turn the event into a payment state change. Failures retry with exponential backoff, then move to a dead-letter state you can replay.
4. **Rank, do not trust order.** A payment only moves to a higher state, and the refunded amount only grows. A late `processing` after `succeeded` is recorded and ignored.
5. **Ask when unsure.** A refund for a payment never seen before triggers a look-up at the provider first.
6. **Sweep.** On a timer, payments stuck in Created or Processing are checked against the provider and corrected.

## Run it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run --project src/WebhookInbox.Api --urls http://localhost:5081
```

Open http://localhost:5081 and click through the scenarios. With Docker, the inbox is kept in a named volume:

```bash
docker compose up --build
```

The dashboard is then at http://localhost:8080.

## Simulator scenarios

Each scenario sends signed webhooks to the service itself.

| Scenario | What it sends | Expected result |
| --- | --- | --- |
| `out-of-order` | succeeded, created, succeeded again, processing | One duplicate rejected. Payment ends Succeeded |
| `missed-webhook` | created and processing only. The provider holds Succeeded | Payment stays Processing until the sweep corrects it |
| `refunds-reversed` | succeeded, full refund, then the earlier partial refund | Payment ends Refunded with the full amount |
| `razorpay-duplicates` | authorized, captured, captured again | One duplicate rejected. Payment ends Succeeded |
| `poison` | A correctly signed event with no `data.object` | Retries with backoff, then lands in the dead-letter state |

Run one from the command line:

```bash
curl -X POST localhost:5081/simulate/out-of-order
curl localhost:5081/admin/payments
```

## Endpoints

| Method | Path | What it does |
| --- | --- | --- |
| POST | `/webhooks/stripe` | Stripe receiver |
| POST | `/webhooks/razorpay` | Razorpay receiver. Needs `X-Razorpay-Event-Id` |
| GET | `/admin/events?status=Dead` | Inbox contents, optionally by status |
| GET | `/admin/payments` | Current state and history of every payment |
| POST | `/admin/events/{provider}/{eventId}/replay` | Replays a dead-lettered event |
| POST | `/admin/sweep?stuckAfterMinutes=30` | Runs the provider sweep now |
| POST | `/simulate/{scenario}` | Sends a scenario's webhooks (disable with `Simulator:Enabled=false`) |

## Configuration

| Setting | Default | Purpose |
| --- | --- | --- |
| `Webhooks:Stripe:Secret` | `whsec_sandbox_secret` | Stripe endpoint signing secret |
| `Webhooks:Razorpay:Secret` | `razorpay_sandbox_secret` | Razorpay webhook secret |
| `Providers:Stripe:ApiKey` | empty | When set, the sweep and look-ups call the real Stripe API. Otherwise a simulated provider is used |
| `Inbox:Path` | `./data/inbox` | Where events are stored |
| `Processing:MaxAttempts` | `5` | Attempts before an event is dead-lettered |
| `Processing:BaseRetryDelaySeconds` | `2` | First retry delay. Doubles each attempt |
| `Sweep:IntervalMinutes` | `60` | How often the sweep runs |
| `Sweep:StuckAfterMinutes` | `30` | How long a payment can sit in Created or Processing before the sweep checks it |

Change the sandbox secrets before pointing a real provider at this service.

## Tests

```bash
dotnet test
```

34 tests cover signature checks (including secret rotation and stale timestamps), event mapping, the ledger, the file inbox under concurrent duplicate deliveries, retries and dead-lettering with a controllable clock, replay, rebuild after restart, the sweep, and the HTTP flow end to end. One ledger test applies four events in all 24 possible orders and checks they all end in the same state.

## Design decisions

- [0001: Store every webhook before processing it](docs/decisions/0001-store-before-processing.md)
- [0002: Decide payment state by rank, not by arrival order](docs/decisions/0002-state-by-rank-not-arrival.md)
- [0003: Start with a file-based inbox behind an interface](docs/decisions/0003-file-inbox-behind-an-interface.md)

## Limits

- The admin and simulator endpoints have no authentication. Put them behind your own auth or turn the simulator off.
- The file inbox suits a demo or a low-volume service. Use a database-backed `IInboxStore` for production volume.
- Payment intents and refunds are modelled. Disputes and subscriptions are not.
- Only Stripe has a real API client for look-ups. Razorpay look-ups use the simulated provider.

## License

[MIT](LICENSE)
