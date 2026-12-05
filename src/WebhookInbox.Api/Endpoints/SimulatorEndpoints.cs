using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WebhookInbox.Api.Processing;
using WebhookInbox.Api.Providers;
using WebhookInbox.Api.Signatures;

namespace WebhookInbox.Api.Endpoints;

/// <summary>
/// Sends signed provider-shaped webhooks to this service the way providers misbehave in
/// production: out of order, twice, or not at all. Turn off with Simulator:Enabled=false.
/// </summary>
public static class SimulatorEndpoints
{
    public static readonly string[] Scenarios = ["out-of-order", "missed-webhook", "refunds-reversed", "razorpay-duplicates", "poison"];

    public static void MapSimulatorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/simulate", () => Scenarios);

        app.MapPost("/simulate/{scenario}", async (string scenario, HttpContext http, IHttpClientFactory factory, WebhookSecrets secrets, ProviderRegistry providers, TimeProvider clock, CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var client = factory.CreateClient();
            client.BaseAddress = new Uri(baseUrl);
            var sim = new Sender(client, secrets, clock);
            var stripe = providers.Simulated("stripe");
            var pi = Id("pi_sim");

            switch (scenario)
            {
                case "out-of-order":
                    {
                        var created = Stripe.PaymentIntent("payment_intent.created", pi, "requires_payment_method", 4200);
                        var processing = Stripe.PaymentIntent("payment_intent.processing", pi, "processing", 4200);
                        var succeeded = Stripe.PaymentIntent("payment_intent.succeeded", pi, "succeeded", 4200);
                        stripe?.Set(new ProviderPayment(pi, PaymentState.Succeeded, 4200, 0, "usd"));
                        await sim.StripeAsync(succeeded, ct);
                        await sim.StripeAsync(created, ct);
                        await sim.StripeAsync(succeeded, ct);
                        await sim.StripeAsync(processing, ct);
                        break;
                    }

                case "missed-webhook":
                    stripe?.Set(new ProviderPayment(pi, PaymentState.Succeeded, 1999, 0, "usd"));
                    await sim.StripeAsync(Stripe.PaymentIntent("payment_intent.created", pi, "requires_payment_method", 1999), ct);
                    await sim.StripeAsync(Stripe.PaymentIntent("payment_intent.processing", pi, "processing", 1999), ct);
                    break;

                case "refunds-reversed":
                    stripe?.Set(new ProviderPayment(pi, PaymentState.Refunded, 10000, 10000, "usd"));
                    await sim.StripeAsync(Stripe.PaymentIntent("payment_intent.succeeded", pi, "succeeded", 10000), ct);
                    await sim.StripeAsync(Stripe.ChargeRefunded(pi, 10000, 10000), ct);
                    await sim.StripeAsync(Stripe.ChargeRefunded(pi, 10000, 2500), ct);
                    break;

                case "razorpay-duplicates":
                    {
                        var pay = Id("pay_sim");
                        var authorized = Razorpay.Payment("payment.authorized", pay, "authorized", 50000);
                        var captured = Razorpay.Payment("payment.captured", pay, "captured", 50000);
                        await sim.RazorpayAsync(authorized, ct);
                        await sim.RazorpayAsync(captured, ct);
                        await sim.RazorpayAsync(captured, ct);
                        break;
                    }

                case "poison":
                    await sim.StripeAsync(new SimEvent(Id("evt"), "{\"id\":\"EVENT_ID\",\"type\":\"payment_intent.succeeded\"}"), ct);
                    break;

                default:
                    return Results.NotFound(new { error = $"Unknown scenario. Try one of: {string.Join(", ", Scenarios)}." });
            }

            return Results.Ok(new { scenario, paymentId = scenario == "poison" ? null : pi, deliveries = sim.Deliveries });
        });
    }

    internal static string Id(string prefix) => $"{prefix}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";

    internal sealed record SimEvent(string EventId, string Json);

    internal static class Stripe
    {
        public static SimEvent PaymentIntent(string type, string pi, string status, long amount) =>
            Event(type, new JsonObject { ["id"] = pi, ["object"] = "payment_intent", ["status"] = status, ["amount"] = amount, ["currency"] = "usd" });

        public static SimEvent ChargeRefunded(string pi, long amount, long refunded) =>
            Event("charge.refunded", new JsonObject
            {
                ["id"] = Id("ch_sim"),
                ["object"] = "charge",
                ["payment_intent"] = pi,
                ["amount"] = amount,
                ["amount_refunded"] = refunded,
                ["refunded"] = refunded >= amount,
                ["currency"] = "usd",
            });

        private static SimEvent Event(string type, JsonObject obj)
        {
            var id = Id("evt");
            var json = new JsonObject
            {
                ["id"] = id,
                ["object"] = "event",
                ["type"] = type,
                ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["data"] = new JsonObject { ["object"] = obj },
            };
            return new SimEvent(id, json.ToJsonString());
        }
    }

    internal static class Razorpay
    {
        public static SimEvent Payment(string type, string id, string status, long amount)
        {
            var json = new JsonObject
            {
                ["entity"] = "event",
                ["event"] = type,
                ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["payload"] = new JsonObject
                {
                    ["payment"] = new JsonObject
                    {
                        ["entity"] = new JsonObject { ["id"] = id, ["entity"] = "payment", ["amount"] = amount, ["currency"] = "INR", ["status"] = status },
                    },
                },
            };
            return new SimEvent(Id("rzp_evt"), json.ToJsonString());
        }
    }

    internal sealed class Sender(HttpClient client, WebhookSecrets secrets, TimeProvider clock)
    {
        public List<object> Deliveries { get; } = [];

        public async Task StripeAsync(SimEvent e, CancellationToken ct)
        {
            var json = e.Json.Replace("EVENT_ID", e.EventId);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Stripe-Signature", StripeSignature.Sign(json, secrets.Stripe, clock.GetUtcNow()));
            await SendAsync(request, e.EventId, ct);
        }

        public async Task RazorpayAsync(SimEvent e, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/razorpay")
            {
                Content = new StringContent(e.Json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Razorpay-Signature", RazorpaySignature.Sign(e.Json, secrets.Razorpay));
            request.Headers.Add("X-Razorpay-Event-Id", e.EventId);
            await SendAsync(request, e.EventId, ct);
        }

        private async Task SendAsync(HttpRequestMessage request, string eventId, CancellationToken ct)
        {
            using var response = await client.SendAsync(request, ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            Deliveries.Add(new { eventId, httpStatus = (int)response.StatusCode, result = body?["status"]?.GetValue<string>() ?? body?["error"]?.GetValue<string>() });
        }
    }
}
