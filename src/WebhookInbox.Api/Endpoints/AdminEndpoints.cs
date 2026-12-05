using System.Text.Json.Nodes;
using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Processing;

namespace WebhookInbox.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin");

        admin.MapGet("/events", async (InboxStatus? status, IInboxStore store, CancellationToken ct) =>
            (await store.ListAsync(ct))
                .Where(e => status is null || e.Status == status)
                .OrderByDescending(e => e.ReceivedAt)
                .Select(e => new
                {
                    e.Provider,
                    e.EventId,
                    Type = EventType(e.Payload),
                    e.Status,
                    e.Attempts,
                    e.ReceivedAt,
                    e.ProcessedAt,
                    e.NextAttemptAt,
                    e.LastError,
                    e.Note,
                }));

        admin.MapGet("/payments", (PaymentLedger ledger) => ledger.All());

        admin.MapGet("/payments/{provider}/{paymentId}", (string provider, string paymentId, PaymentLedger ledger) =>
            ledger.Get(provider, paymentId) is { } payment ? Results.Ok(payment) : Results.NotFound());

        admin.MapPost("/events/{provider}/{eventId}/replay", async (string provider, string eventId, InboxProcessor processor, CancellationToken ct) =>
            await processor.ReplayAsync(provider, eventId, ct)
                ? Results.Ok(new { status = "replayed" })
                : Results.Conflict(new { error = "Only dead-lettered events can be replayed." }));

        admin.MapPost("/process", async (InboxProcessor processor, CancellationToken ct) =>
            Results.Ok(new { processed = await processor.ProcessPendingAsync(ct) }));

        admin.MapPost("/sweep", async (double? stuckAfterMinutes, InboxProcessor processor, CancellationToken ct) =>
            Results.Ok(await processor.SweepAsync(TimeSpan.FromMinutes(stuckAfterMinutes ?? 30), ct)));
    }

    private static string? EventType(string payload)
    {
        try
        {
            var node = JsonNode.Parse(payload);
            return (node?["type"] ?? node?["event"])?.GetValue<string>();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
