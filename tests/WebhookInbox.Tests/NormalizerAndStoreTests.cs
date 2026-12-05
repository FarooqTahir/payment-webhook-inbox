using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Processing;
using WebhookInbox.Api.Providers;

namespace WebhookInbox.Tests;

public class NormalizerTests
{
    [Fact]
    public void Maps_stripe_payment_intent_events_to_states()
    {
        var e = EventNormalizer.Normalize("stripe", "evt_1", Events.StripePaymentIntent("evt_1", "payment_intent.succeeded", "pi_9"))!;

        Assert.Equal("pi_9", e.PaymentId);
        Assert.Equal(PaymentState.Succeeded, e.State);
        Assert.Equal(4200L, e.Amount);
    }

    [Fact]
    public void Tells_partial_refunds_from_full_ones()
    {
        var partial = EventNormalizer.Normalize("stripe", "e1", Events.StripeRefund("e1", "pi_9", 4200, 1000))!;
        var full = EventNormalizer.Normalize("stripe", "e2", Events.StripeRefund("e2", "pi_9", 4200, 4200))!;

        Assert.Equal(PaymentState.PartiallyRefunded, partial.State);
        Assert.Equal(PaymentState.Refunded, full.State);
    }

    [Fact]
    public void Maps_razorpay_capture_to_succeeded()
    {
        var e = EventNormalizer.Normalize("razorpay", "rzp_1", Events.RazorpayPayment("payment.captured", "pay_1"))!;

        Assert.Equal(PaymentState.Succeeded, e.State);
        Assert.Equal("pay_1", e.PaymentId);
    }

    [Fact]
    public void Returns_null_for_event_types_the_ledger_does_not_use()
    {
        Assert.Null(EventNormalizer.Normalize("stripe", "evt_1", Events.StripePaymentIntent("evt_1", "customer.created", "cus_1")));
    }

    [Fact]
    public void Throws_on_a_payload_it_cannot_read()
    {
        Assert.Throws<UnsupportedPayloadException>(() => EventNormalizer.Normalize("stripe", "evt_1", "{\"id\":\"evt_1\",\"type\":\"payment_intent.succeeded\"}"));
        Assert.Throws<UnsupportedPayloadException>(() => EventNormalizer.Normalize("stripe", "evt_1", "not json"));
    }

    [Fact]
    public void Maps_a_stripe_api_payment_intent_with_a_partial_refund()
    {
        var pi = System.Text.Json.Nodes.JsonNode.Parse("{\"id\":\"pi_1\",\"status\":\"succeeded\",\"amount\":5000,\"currency\":\"usd\",\"latest_charge\":{\"amount_refunded\":1200}}")!;

        var payment = StripeApiProvider.Map(pi);

        Assert.Equal(PaymentState.PartiallyRefunded, payment.State);
        Assert.Equal(1200L, payment.AmountRefunded);
    }
}

public class FileInboxStoreTests
{
    private static InboxEvent New(string id) => new()
    {
        Provider = "stripe",
        EventId = id,
        Payload = "{}",
        ReceivedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Accepts_an_event_id_only_once()
    {
        using var dir = new TempDir();
        var store = new FileInboxStore(dir.Path);

        Assert.True(await store.TryAddAsync(New("evt_1")));
        Assert.False(await store.TryAddAsync(New("evt_1")));
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Concurrent_deliveries_of_one_event_are_accepted_once()
    {
        using var dir = new TempDir();
        var store = new FileInboxStore(dir.Path);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.TryAddAsync(New("evt_race")))));

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task Survives_a_new_store_instance_over_the_same_folder()
    {
        using var dir = new TempDir();
        await new FileInboxStore(dir.Path).TryAddAsync(New("evt_1"));

        var reopened = await new FileInboxStore(dir.Path).GetAsync("stripe", "evt_1");

        Assert.NotNull(reopened);
        Assert.Equal(InboxStatus.Pending, reopened!.Status);
    }
}
