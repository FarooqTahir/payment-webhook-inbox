using WebhookInbox.Api.Processing;

namespace WebhookInbox.Tests;

public class LedgerTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private static PaymentEvent Pi(string type, PaymentState state) =>
        new("stripe", Guid.NewGuid().ToString(), type, "pi_1", state, 4200, null, "usd");

    private static PaymentEvent Refund(long refunded) =>
        new("stripe", Guid.NewGuid().ToString(), "charge.refunded", "pi_1", refunded >= 4200 ? PaymentState.Refunded : PaymentState.PartiallyRefunded, 4200, refunded, "usd");

    [Fact]
    public void Succeeded_arriving_first_is_not_undone_by_older_events()
    {
        var ledger = new PaymentLedger();

        ledger.Apply(Pi("payment_intent.succeeded", PaymentState.Succeeded), At, "test");
        ledger.Apply(Pi("payment_intent.created", PaymentState.Created), At, "test");
        var late = ledger.Apply(Pi("payment_intent.processing", PaymentState.Processing), At, "test");

        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_1")!.State);
        Assert.False(late.Changed);
        Assert.Contains("ignored", late.Note);
    }

    [Fact]
    public void A_late_failure_does_not_overwrite_a_success()
    {
        var ledger = new PaymentLedger();

        ledger.Apply(Pi("payment_intent.succeeded", PaymentState.Succeeded), At, "test");
        ledger.Apply(Pi("payment_intent.payment_failed", PaymentState.Failed), At, "test");

        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_1")!.State);
    }

    [Fact]
    public void A_success_after_a_failed_attempt_wins()
    {
        var ledger = new PaymentLedger();

        ledger.Apply(Pi("payment_intent.payment_failed", PaymentState.Failed), At, "test");
        ledger.Apply(Pi("payment_intent.succeeded", PaymentState.Succeeded), At, "test");

        Assert.Equal(PaymentState.Succeeded, ledger.Get("stripe", "pi_1")!.State);
    }

    [Fact]
    public void Refunds_arriving_in_reverse_keep_the_largest_refunded_amount()
    {
        var ledger = new PaymentLedger();

        ledger.Apply(Pi("payment_intent.succeeded", PaymentState.Succeeded), At, "test");
        ledger.Apply(Refund(4200), At, "test");
        ledger.Apply(Refund(1000), At, "test");

        var payment = ledger.Get("stripe", "pi_1")!;
        Assert.Equal(PaymentState.Refunded, payment.State);
        Assert.Equal(4200, payment.AmountRefunded);
    }

    [Fact]
    public void Every_arrival_order_gives_the_same_final_state()
    {
        var events = new[]
        {
            Pi("payment_intent.created", PaymentState.Created),
            Pi("payment_intent.processing", PaymentState.Processing),
            Pi("payment_intent.succeeded", PaymentState.Succeeded),
            Refund(1000),
        };

        foreach (var order in Permutations(events))
        {
            var ledger = new PaymentLedger();
            foreach (var e in order)
            {
                ledger.Apply(e, At, "test");
            }

            var payment = ledger.Get("stripe", "pi_1")!;
            Assert.Equal(PaymentState.PartiallyRefunded, payment.State);
            Assert.Equal(1000, payment.AmountRefunded);
        }
    }

    private static IEnumerable<IReadOnlyList<T>> Permutations<T>(IReadOnlyList<T> items)
    {
        if (items.Count <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, j) => j != i).ToList();
            foreach (var tail in Permutations(rest))
            {
                yield return new[] { items[i] }.Concat(tail).ToList();
            }
        }
    }
}
