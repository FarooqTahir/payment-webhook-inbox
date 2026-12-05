# 0002: Decide payment state by rank, not by arrival order

Status: accepted

## Context

Stripe does not guarantee the order of webhook delivery. A `payment_intent.succeeded` can arrive before the `payment_intent.processing` it follows. Sorting by the event's created time does not fix this, because events can share the same second and a late retry still carries its original time.

## Decision

Each payment state has a rank: Created, Processing, Failed, Succeeded, PartiallyRefunded, Refunded. An event can only move a payment to a higher rank. The refunded amount can only grow. When an event is ambiguous, such as a refund for a payment we have never seen, the processor reads the current payment from the provider before applying it.

## Consequences

- The final state is the same whatever order the events arrive in. A test checks every ordering of four events.
- An event that arrives late is recorded in the payment history as ignored, so the reason is visible.
- A retry after a failure works because Succeeded outranks Failed. The reverse cannot happen, so a late failure never overwrites a success.
- A model that needs transitions back down, such as a dispute reopening, would need explicit rules for those events instead of rank alone.
