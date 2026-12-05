using System.Text.Json.Nodes;

namespace WebhookInbox.Api.Processing;

/// <summary>Payment states, ordered so a higher value always wins over a lower one.</summary>
public enum PaymentState
{
    Created = 0,
    Processing = 1,
    Failed = 2,
    Succeeded = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
}

/// <summary>A provider event reduced to what the payment state machine needs.</summary>
public sealed record PaymentEvent(
    string Provider,
    string EventId,
    string Type,
    string PaymentId,
    PaymentState State,
    long? Amount,
    long? AmountRefunded,
    string? Currency);

public sealed class UnsupportedPayloadException(string message) : Exception(message);

public static class EventNormalizer
{
    /// <summary>Returns null for event types the inbox stores but does not act on.</summary>
    public static PaymentEvent? Normalize(string provider, string eventId, string payload) => provider switch
    {
        "stripe" => Stripe(eventId, Parse(payload)),
        "razorpay" => Razorpay(eventId, Parse(payload)),
        _ => throw new UnsupportedPayloadException($"Unknown provider '{provider}'."),
    };

    private static JsonNode Parse(string payload)
    {
        try
        {
            return JsonNode.Parse(payload) ?? throw new UnsupportedPayloadException("Payload is empty.");
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new UnsupportedPayloadException($"Payload is not valid JSON: {e.Message}");
        }
    }

    private static PaymentEvent? Stripe(string eventId, JsonNode root)
    {
        var type = Str(root, "type") ?? throw new UnsupportedPayloadException("Stripe event has no type.");
        var obj = root["data"]?["object"] ?? throw new UnsupportedPayloadException("Stripe event has no data.object.");

        PaymentState? state = type switch
        {
            "payment_intent.created" => PaymentState.Created,
            "payment_intent.processing" => PaymentState.Processing,
            "payment_intent.payment_failed" => PaymentState.Failed,
            "payment_intent.canceled" => PaymentState.Failed,
            "payment_intent.succeeded" => PaymentState.Succeeded,
            _ => null,
        };

        if (state is not null)
        {
            var id = Str(obj, "id") ?? throw new UnsupportedPayloadException("payment_intent has no id.");
            return new PaymentEvent("stripe", eventId, type, id, state.Value, Long(obj, "amount"), null, Str(obj, "currency"));
        }

        if (type == "charge.refunded")
        {
            var paymentId = Str(obj, "payment_intent") ?? throw new UnsupportedPayloadException("charge has no payment_intent.");
            var amount = Long(obj, "amount");
            var refunded = Long(obj, "amount_refunded");
            return new PaymentEvent("stripe", eventId, type, paymentId, RefundState(amount, refunded), amount, refunded, Str(obj, "currency"));
        }

        return null;
    }

    private static PaymentEvent? Razorpay(string eventId, JsonNode root)
    {
        var type = Str(root, "event") ?? throw new UnsupportedPayloadException("Razorpay event has no event name.");
        var payment = root["payload"]?["payment"]?["entity"];

        PaymentState? state = type switch
        {
            "payment.authorized" => PaymentState.Processing,
            "payment.failed" => PaymentState.Failed,
            "payment.captured" => PaymentState.Succeeded,
            _ => null,
        };

        if (state is not null || type == "refund.processed")
        {
            if (payment is null)
            {
                throw new UnsupportedPayloadException("Razorpay event has no payload.payment.entity.");
            }

            var id = Str(payment, "id") ?? throw new UnsupportedPayloadException("Razorpay payment has no id.");
            var amount = Long(payment, "amount");
            var refunded = Long(payment, "amount_refunded");
            var resolved = state ?? RefundState(amount, refunded);
            return new PaymentEvent("razorpay", eventId, type, id, resolved, amount, type == "refund.processed" ? refunded : null, Str(payment, "currency"));
        }

        return null;
    }

    private static PaymentState RefundState(long? amount, long? refunded) =>
        amount is not null && refunded is not null && refunded >= amount
            ? PaymentState.Refunded
            : PaymentState.PartiallyRefunded;

    private static string? Str(JsonNode? node, string name) =>
        node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Long(JsonNode? node, string name) =>
        node?[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
}
