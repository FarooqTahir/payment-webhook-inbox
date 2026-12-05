using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using WebhookInbox.Api.Processing;

namespace WebhookInbox.Api.Providers;

public sealed record ProviderPayment(string PaymentId, PaymentState State, long? Amount, long AmountRefunded, string? Currency);

/// <summary>Reads the current state of a payment straight from the provider.</summary>
public interface IPaymentProvider
{
    string Name { get; }

    Task<ProviderPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default);
}

/// <summary>
/// Stands in for the provider in the demo and in tests. It holds the "true" state of each
/// payment, which the simulator sets before it sends (or deliberately drops) webhooks.
/// </summary>
public sealed class SimulatedProvider(string name) : IPaymentProvider
{
    private readonly ConcurrentDictionary<string, ProviderPayment> _payments = new();

    public string Name => name;

    public void Set(ProviderPayment payment) => _payments[payment.PaymentId] = payment;

    public Task<ProviderPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default) =>
        Task.FromResult(_payments.GetValueOrDefault(paymentId));
}

/// <summary>
/// Reads a PaymentIntent from the Stripe REST API with a plain HttpClient.
/// Used when Providers:Stripe:ApiKey is set; otherwise the simulated provider is used.
/// </summary>
public sealed class StripeApiProvider(HttpClient http, string apiKey) : IPaymentProvider
{
    public string Name => "stripe";

    public async Task<ProviderPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/payment_intents/{Uri.EscapeDataString(paymentId)}?expand[]=latest_charge");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
        return Map(body);
    }

    internal static ProviderPayment Map(JsonNode pi)
    {
        var amount = pi["amount"]?.GetValue<long>();
        var refunded = pi["latest_charge"] is JsonObject charge ? charge["amount_refunded"]?.GetValue<long>() ?? 0 : 0;
        var state = pi["status"]?.GetValue<string>() switch
        {
            "succeeded" when refunded > 0 && refunded >= amount => PaymentState.Refunded,
            "succeeded" when refunded > 0 => PaymentState.PartiallyRefunded,
            "succeeded" => PaymentState.Succeeded,
            "processing" or "requires_capture" => PaymentState.Processing,
            "canceled" => PaymentState.Failed,
            _ => PaymentState.Created,
        };

        return new ProviderPayment(pi["id"]!.GetValue<string>(), state, amount, refunded, pi["currency"]?.GetValue<string>());
    }
}

public sealed class ProviderRegistry(IEnumerable<IPaymentProvider> providers)
{
    private readonly Dictionary<string, IPaymentProvider> _byName = providers.ToDictionary(p => p.Name);

    public IPaymentProvider? Get(string name) => _byName.GetValueOrDefault(name);

    public SimulatedProvider? Simulated(string name) => Get(name) as SimulatedProvider;
}
