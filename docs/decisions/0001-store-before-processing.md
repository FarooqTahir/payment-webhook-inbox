# 0001: Store every webhook before processing it

Status: accepted

## Context

Stripe and Razorpay deliver webhooks at least once. They retry when an endpoint is slow or returns an error, so the same event can arrive several times, and different events for the same payment can arrive in any order. A handler that does its work inside the HTTP request has two problems. A slow step makes the provider retry, which multiplies duplicates. A failing step loses the event unless the provider happens to retry it.

## Decision

The webhook endpoints verify the signature, store the raw body under the provider's event ID and return 200. A background processor reads the inbox and does the real work. Duplicate deliveries are detected by event ID when they are stored, before any processing.

## Consequences

- The provider gets a fast 200 for every valid delivery, including repeats, so it stops retrying.
- A failure in processing never loses the event. It is retried with exponential backoff and moved to a dead-letter state after the last attempt, where it can be replayed.
- The stored raw events are the source of truth. Payment state is rebuilt from them at startup.
- There is a short delay between acknowledgment and the payment state changing. Callers that need the result read it from the ledger, not from the webhook response.
