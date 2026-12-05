using System.Text.Json.Nodes;
using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Processing;
using WebhookInbox.Api.Signatures;

namespace WebhookInbox.Api.Endpoints;

/// <summary>
/// Receivers do three things only: verify the signature, store the raw event once, acknowledge.
/// Processing happens later in <see cref="InboxProcessor"/>, so a slow or failing step never
/// makes the provider retry a delivery we already have.
/// </summary>
public static class WebhookEndpoints
{
    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/stripe", async (HttpRequest http, WebhookSecrets secrets, IInboxStore store, InboxProcessor processor, TimeProvider clock, CancellationToken ct) =>
        {
            var payload = await ReadBodyAsync(http, ct);
            var check = StripeSignature.Verify(payload, http.Headers["Stripe-Signature"], secrets.Stripe, clock.GetUtcNow());
            if (!check.Valid)
            {
                return Results.BadRequest(new { error = check.Error });
            }

            var eventId = TryEventId(payload);
            if (eventId is null)
            {
                return Results.BadRequest(new { error = "Event body has no id." });
            }

            return await AcceptAsync("stripe", eventId, payload, store, processor, clock, ct);
        });

        app.MapPost("/webhooks/razorpay", async (HttpRequest http, WebhookSecrets secrets, IInboxStore store, InboxProcessor processor, TimeProvider clock, CancellationToken ct) =>
        {
            var payload = await ReadBodyAsync(http, ct);
            var check = RazorpaySignature.Verify(payload, http.Headers["X-Razorpay-Signature"], secrets.Razorpay);
            if (!check.Valid)
            {
                return Results.BadRequest(new { error = check.Error });
            }

            string? eventId = http.Headers["X-Razorpay-Event-Id"];
            if (string.IsNullOrWhiteSpace(eventId))
            {
                return Results.BadRequest(new { error = "Missing X-Razorpay-Event-Id header." });
            }

            return await AcceptAsync("razorpay", eventId, payload, store, processor, clock, ct);
        });
    }

    private static async Task<IResult> AcceptAsync(string provider, string eventId, string payload, IInboxStore store, InboxProcessor processor, TimeProvider clock, CancellationToken ct)
    {
        var added = await store.TryAddAsync(new InboxEvent
        {
            Provider = provider,
            EventId = eventId,
            Payload = payload,
            ReceivedAt = clock.GetUtcNow(),
        }, ct);

        if (!added)
        {
            return Results.Ok(new { status = "duplicate", eventId });
        }

        processor.Notify();
        return Results.Ok(new { status = "accepted", eventId });
    }

    private static async Task<string> ReadBodyAsync(HttpRequest http, CancellationToken ct)
    {
        using var reader = new StreamReader(http.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private static string? TryEventId(string payload)
    {
        try
        {
            return JsonNode.Parse(payload)?["id"]?.GetValue<string>();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
