using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using WebhookInbox.Api.Signatures;

namespace WebhookInbox.Tests;

public class ApiTests
{
    private const string StripeSecret = "whsec_sandbox_secret";

    private static HttpRequestMessage SignedStripe(string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Stripe-Signature", StripeSignature.Sign(json, StripeSecret, DateTimeOffset.UtcNow));
        return request;
    }

    private static async Task<string?> StatusAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["status"]?.GetValue<string>();

    private static async Task<JsonNode?> PaymentAsync(HttpClient client, string provider, string id)
    {
        var response = await client.GetAsync($"/admin/payments/{provider}/{id}");
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync()) : null;
    }

    [Fact]
    public async Task Accepts_a_signed_webhook_once_and_reports_the_repeat_as_duplicate()
    {
        await using var host = await InboxHost.StartAsync();
        var json = Events.StripePaymentIntent("evt_api_1", "payment_intent.succeeded", "pi_api_1");

        var first = await host.Client.SendAsync(SignedStripe(json));
        var second = await host.Client.SendAsync(SignedStripe(json));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("accepted", await StatusAsync(first));
        Assert.Equal("duplicate", await StatusAsync(second));

        var payment = await InboxHost.EventuallyAsync(() => PaymentAsync(host.Client, "stripe", "pi_api_1"), p => p is not null);
        Assert.Equal("Succeeded", payment!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Rejects_a_webhook_with_a_bad_signature()
    {
        await using var host = await InboxHost.StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe")
        {
            Content = new StringContent("{\"id\":\"evt_x\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Stripe-Signature", $"t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()},v1=00");

        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var events = JsonNode.Parse(await host.Client.GetStringAsync("/admin/events"))!.AsArray();
        Assert.Empty(events);
    }

    [Fact]
    public async Task Rejects_a_razorpay_webhook_without_an_event_id()
    {
        await using var host = await InboxHost.StartAsync();
        var json = Events.RazorpayPayment("payment.captured", "pay_1");
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/razorpay")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Razorpay-Signature", RazorpaySignature.Sign(json, "razorpay_sandbox_secret"));

        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Out_of_order_scenario_ends_with_the_payment_succeeded()
    {
        await using var host = await InboxHost.StartAsync();

        var run = JsonNode.Parse(await (await host.Client.PostAsync("/simulate/out-of-order", null)).Content.ReadAsStringAsync())!;
        var pi = run["paymentId"]!.GetValue<string>();
        var results = run["deliveries"]!.AsArray().Select(d => d!["result"]!.GetValue<string>()).ToArray();

        Assert.Equal(new[] { "accepted", "accepted", "duplicate", "accepted" }, results);
        var payment = await InboxHost.EventuallyAsync(() => PaymentAsync(host.Client, "stripe", pi), p => p?["history"]?.AsArray().Count == 3);
        Assert.Equal("Succeeded", payment!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Sweep_recovers_the_payment_from_the_missed_webhook_scenario()
    {
        await using var host = await InboxHost.StartAsync();
        var run = JsonNode.Parse(await (await host.Client.PostAsync("/simulate/missed-webhook", null)).Content.ReadAsStringAsync())!;
        var pi = run["paymentId"]!.GetValue<string>();

        var stuck = await InboxHost.EventuallyAsync(() => PaymentAsync(host.Client, "stripe", pi), p => p?["state"]?.GetValue<string>() == "Processing");
        Assert.Equal("Processing", stuck!["state"]!.GetValue<string>());

        var sweep = await host.Client.PostAsync("/admin/sweep?stuckAfterMinutes=0", null);
        var corrections = JsonNode.Parse(await sweep.Content.ReadAsStringAsync())!.AsArray();

        Assert.Single(corrections);
        Assert.Equal("Succeeded", (await PaymentAsync(host.Client, "stripe", pi))!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Replay_endpoint_refuses_events_that_are_not_dead()
    {
        await using var host = await InboxHost.StartAsync();
        var json = Events.StripePaymentIntent("evt_live", "payment_intent.created", "pi_live");
        await host.Client.SendAsync(SignedStripe(json));

        var response = await host.Client.PostAsJsonAsync("/admin/events/stripe/evt_live/replay", new { });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}
