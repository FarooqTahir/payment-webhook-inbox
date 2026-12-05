# 0003: Start with a file-based inbox behind an interface

Status: accepted

## Context

The inbox needs durable storage and an atomic "insert if new" to reject duplicates under concurrent deliveries. PostgreSQL with a unique key on provider and event ID is the usual production choice. For a project people should be able to run with one command, a database adds setup before the first request.

## Decision

Define `IInboxStore` and ship `FileInboxStore`, which writes one JSON file per event. A new event is written to a temp file and moved into place without overwrite, which fails if the file already exists. That gives the same "insert if new" guarantee as a unique key.

## Consequences

- `dotnet run` or `docker compose up` is enough, and the inbox survives restarts through a mounted volume.
- Listing scans the folder, which is fine for a demo and slow for millions of events.
- A PostgreSQL store is a drop-in implementation of `IInboxStore` using `INSERT ... ON CONFLICT DO NOTHING` on `(provider, event_id)` and an index on status and next attempt time.
