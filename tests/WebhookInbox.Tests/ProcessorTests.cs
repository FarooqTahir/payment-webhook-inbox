using Microsoft.Extensions.Logging.Abstractions;
using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Processing;
using WebhookInbox.Api.Providers;

namespace WebhookInbox.Tests;

public class ProcessorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
    private readonly SimulatedProvider _stripe = new("stripe");
    private readonly ProcessingOptions _options = new() { MaxAttempts = 3, BaseRetryDelaySeconds = 10 };

    public void Dispose() => _dir.Dispose();

    private (FileInboxStore Store, PaymentLedger Ledger, InboxProcessor Processor) Create()
    {
        var store = new FileInboxStore(_dir.Path);
        var ledger = new PaymentLedger();
        var processor = new InboxProcessor(store, ledger, new ProviderRegistry([_stripe]), _clock, _options, NullLogger<InboxProcessor>.Instance);
        return (store, ledger, processor);
    }

    private InboxEvent Stripe(string eventId, string payload) => new()
    {
        Provider = "stripe",
        EventId = eventId,
        Payload = payload,
        ReceivedAt = _clock.GetUtcNow(),
    };

    [Fact]
    public async Task Processes_pending_events_into_payment_state()
    {
        var (store, ledger, processor) = Create();
        await store.TryAddAsync(Stripe("e1", Events.StripePaymentIntent("e1", "payment_intent.succeeded", "pi_1")));
        await store.TryAddAsync(Stripe("e2", Events.StripePaymentIntent("e2", "payment_intent.created", "pi_1")));

        await processor.ProcessPendingAsync();

        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_1")!.State);
        Assert.All((await store.ListAsync()).Select(e => e.Status), s => Assert.Equal(InboxStatus.Processed, s));
    }

    [Fact]
    public async Task Marks_unused_event_types_as_ignored()
    {
        var (store, _, processor) = Create();
        await store.TryAddAsync(Stripe("e1", Events.StripePaymentIntent("e1", "customer.created", "cus_1")));

        await processor.ProcessPendingAsync();

        Assert.Equal(InboxStatus.Ignored, (await store.GetAsync("stripe", "e1"))!.Status);
    }

    [Fact]
    public async Task Retries_with_backoff_then_dead_letters_a_bad_event()
    {
        var (store, _, processor) = Create();
        await store.TryAddAsync(Stripe("bad", "{\"id\":\"bad\",\"type\":\"payment_intent.succeeded\"}"));

        await processor.ProcessPendingAsync();
        var first = (await store.GetAsync("stripe", "bad"))!;
        Assert.Equal(InboxStatus.Retrying, first.Status);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(10), first.NextAttemptAt);

        Assert.Equal(0, await processor.ProcessPendingAsync());

        _clock.Advance(TimeSpan.FromSeconds(10));
        await processor.ProcessPendingAsync();
        Assert.Equal(_clock.GetUtcNow().AddSeconds(20), (await store.GetAsync("stripe", "bad"))!.NextAttemptAt);

        _clock.Advance(TimeSpan.FromSeconds(20));
        await processor.ProcessPendingAsync();
        var dead = (await store.GetAsync("stripe", "bad"))!;
        Assert.Equal(InboxStatus.Dead, dead.Status);
        Assert.Equal(3, dead.Attempts);
        Assert.Contains("data.object", dead.LastError);
    }

    [Fact]
    public async Task Replays_a_dead_event_once_it_can_be_processed()
    {
        var (store, ledger, processor) = Create();
        var good = Events.StripePaymentIntent("e1", "payment_intent.succeeded", "pi_1");
        await store.TryAddAsync(Stripe("e1", good));
        await store.UpdateAsync((await store.GetAsync("stripe", "e1"))! with { Status = InboxStatus.Dead, Attempts = 3 });

        Assert.True(await processor.ReplayAsync("stripe", "e1"));

        Assert.Equal(InboxStatus.Processed, (await store.GetAsync("stripe", "e1"))!.Status);
        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_1")!.State);
        Assert.False(await processor.ReplayAsync("stripe", "e1"));
    }

    [Fact]
    public async Task Looks_up_the_payment_when_a_refund_arrives_for_an_unknown_payment()
    {
        var (store, ledger, processor) = Create();
        _stripe.Set(new ProviderPayment("pi_7", PaymentState.Succeeded, 9000, 0, "usd"));
        await store.TryAddAsync(Stripe("r1", Events.StripeRefund("r1", "pi_7", 9000, 3000)));

        await processor.ProcessPendingAsync();

        var payment = ledger.Get("stripe", "pi_7")!;
        Assert.Equal(PaymentState.PartiallyRefunded, payment.State);
        Assert.Equal(9000L, payment.Amount);
        Assert.Contains(payment.History, h => h.Source == "provider lookup");
    }

    [Fact]
    public async Task Rebuilds_payment_state_from_the_inbox_after_a_restart()
    {
        var (store, _, processor) = Create();
        await store.TryAddAsync(Stripe("e1", Events.StripePaymentIntent("e1", "payment_intent.succeeded", "pi_1")));
        await processor.ProcessPendingAsync();

        var (_, freshLedger, freshProcessor) = Create();
        await freshProcessor.RebuildAsync();

        Assert.Equal(PaymentState.Succeeded, freshLedger.Get("stripe", "pi_1")!.State);
    }

    [Fact]
    public async Task Sweep_fixes_a_payment_whose_final_webhook_never_came()
    {
        var (store, ledger, processor) = Create();
        _stripe.Set(new ProviderPayment("pi_2", PaymentState.Succeeded, 1999, 0, "usd"));
        await store.TryAddAsync(Stripe("e1", Events.StripePaymentIntent("e1", "payment_intent.processing", "pi_2", 1999)));
        await processor.ProcessPendingAsync();

        Assert.Empty(await processor.SweepAsync(TimeSpan.FromMinutes(30)));

        _clock.Advance(TimeSpan.FromMinutes(31));
        var corrections = await processor.SweepAsync(TimeSpan.FromMinutes(30));

        var correction = Assert.Single(corrections);
        Assert.Equal(PaymentState.Processing, correction.From);
        Assert.Equal(PaymentState.Succeeded, correction.To);
        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_2")!.State);
    }
}
