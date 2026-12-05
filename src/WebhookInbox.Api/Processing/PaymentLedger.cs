using System.Collections.Concurrent;

namespace WebhookInbox.Api.Processing;

public sealed record PaymentHistoryEntry(DateTimeOffset At, string Source, string Note);

public sealed class PaymentRecord
{
    public required string Provider { get; init; }
    public required string PaymentId { get; init; }
    public PaymentState State { get; set; }
    public long? Amount { get; set; }
    public long AmountRefunded { get; set; }
    public string? Currency { get; set; }
    public required DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<PaymentHistoryEntry> History { get; } = [];
}

public sealed record ApplyResult(bool Changed, string Note);

/// <summary>
/// Current state of every payment, built only from inbox events and provider look-ups.
/// Order of arrival never matters: a state only moves to a higher rank, and the refunded
/// amount only grows. Replaying the same events in any order gives the same result.
/// </summary>
public sealed class PaymentLedger
{
    private readonly ConcurrentDictionary<string, PaymentRecord> _payments = new();

    public static string Key(string provider, string paymentId) => $"{provider}:{paymentId}";

    public PaymentRecord? Get(string provider, string paymentId) =>
        _payments.GetValueOrDefault(Key(provider, paymentId));

    public IReadOnlyList<PaymentRecord> All() =>
        _payments.Values.OrderByDescending(p => p.UpdatedAt).ToList();

    public ApplyResult Apply(PaymentEvent e, DateTimeOffset at, string source)
    {
        var record = _payments.GetOrAdd(Key(e.Provider, e.PaymentId), _ => new PaymentRecord
        {
            Provider = e.Provider,
            PaymentId = e.PaymentId,
            State = e.State,
            FirstSeenAt = at,
            UpdatedAt = at,
        });

        lock (record)
        {
            var before = record.State;
            var beforeRefunded = record.AmountRefunded;

            record.Amount ??= e.Amount;
            record.Currency ??= e.Currency;
            if (e.AmountRefunded is { } refunded && refunded > record.AmountRefunded)
            {
                record.AmountRefunded = refunded;
            }

            var isNew = record.History.Count == 0;
            var advances = e.State > record.State;
            if (advances)
            {
                record.State = e.State;
            }

            var changed = isNew || advances || record.AmountRefunded != beforeRefunded;
            var note = (isNew, advances, changed) switch
            {
                (true, _, _) => $"{e.Type}: first seen as {record.State}",
                (_, true, _) => $"{e.Type}: {before} -> {record.State}",
                (_, false, true) => $"{e.Type}: refunded amount now {record.AmountRefunded}",
                _ => $"{e.Type}: ignored, {e.State} is older than {record.State}",
            };

            record.History.Add(new PaymentHistoryEntry(at, source, note));
            if (changed)
            {
                record.UpdatedAt = at;
            }

            return new ApplyResult(changed, note);
        }
    }
}
