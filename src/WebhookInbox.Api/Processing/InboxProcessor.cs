using System.Threading.Channels;
using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Providers;

namespace WebhookInbox.Api.Processing;

public sealed class ProcessingOptions
{
    public int MaxAttempts { get; set; } = 5;
    public double BaseRetryDelaySeconds { get; set; } = 2;
    public double PollIntervalSeconds { get; set; } = 2;
}

public sealed record SweepCorrection(string Provider, string PaymentId, PaymentState From, PaymentState To);

/// <summary>
/// Works through the inbox in the background. Webhook endpoints only store and acknowledge;
/// everything that can fail happens here, with retries, a dead-letter state and replay.
/// </summary>
public sealed class InboxProcessor(
    IInboxStore store,
    PaymentLedger ledger,
    ProviderRegistry providers,
    TimeProvider clock,
    ProcessingOptions options,
    ILogger<InboxProcessor> logger) : BackgroundService
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _rebuilt = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Rebuilt => _rebuilt.Task;

    public void Notify() => _signal.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RebuildAsync(stoppingToken);
        var poll = TimeSpan.FromSeconds(options.PollIntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Inbox pass failed");
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            wait.CancelAfter(poll);
            try
            {
                await _signal.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Poll interval elapsed: look for retries that are now due.
            }
        }
    }

    /// <summary>Rebuilds payment state from events already processed, so a restart loses nothing.</summary>
    public async Task RebuildAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var e in (await store.ListAsync(ct)).Where(e => e.Status == InboxStatus.Processed))
            {
                if (EventNormalizer.Normalize(e.Provider, e.EventId, e.Payload) is { } paymentEvent)
                {
                    ledger.Apply(paymentEvent, e.ProcessedAt ?? e.ReceivedAt, "rebuild");
                }
            }
        }
        finally
        {
            _gate.Release();
            _rebuilt.TrySetResult();
        }
    }

    public async Task<int> ProcessPendingAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            var due = (await store.ListAsync(ct))
                .Where(e => e.Status == InboxStatus.Pending
                    || (e.Status == InboxStatus.Retrying && e.NextAttemptAt <= now))
                .ToList();

            foreach (var e in due)
            {
                await ProcessOneAsync(e, ct);
            }

            return due.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ReplayAsync(string provider, string eventId, CancellationToken ct = default)
    {
        var e = await store.GetAsync(provider, eventId, ct);
        if (e is null || e.Status != InboxStatus.Dead)
        {
            return false;
        }

        await store.UpdateAsync(e with { Status = InboxStatus.Pending, Attempts = 0, NextAttemptAt = null, LastError = null, Note = "Replayed" }, ct);
        await ProcessPendingAsync(ct);
        return true;
    }

    /// <summary>
    /// Asks the provider about payments stuck in Created or Processing. This catches webhooks
    /// the provider never delivered, which no amount of retrying on our side can recover.
    /// </summary>
    public async Task<IReadOnlyList<SweepCorrection>> SweepAsync(TimeSpan stuckAfter, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var corrections = new List<SweepCorrection>();
        var stuck = ledger.All().Where(p =>
            p.State is PaymentState.Created or PaymentState.Processing
            && now - p.UpdatedAt >= stuckAfter);

        foreach (var payment in stuck)
        {
            var truth = providers.Get(payment.Provider) is { } provider
                ? await provider.GetPaymentAsync(payment.PaymentId, ct)
                : null;
            if (truth is null || truth.State <= payment.State)
            {
                continue;
            }

            var from = payment.State;
            ledger.Apply(ToEvent(payment.Provider, truth), now, "sweep");
            corrections.Add(new SweepCorrection(payment.Provider, payment.PaymentId, from, truth.State));
        }

        if (corrections.Count > 0)
        {
            logger.LogInformation("Sweep corrected {Count} payment(s)", corrections.Count);
        }

        return corrections;
    }

    private async Task ProcessOneAsync(InboxEvent e, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        try
        {
            var paymentEvent = EventNormalizer.Normalize(e.Provider, e.EventId, e.Payload);
            if (paymentEvent is null)
            {
                await store.UpdateAsync(e with { Status = InboxStatus.Ignored, ProcessedAt = now, Attempts = e.Attempts + 1, Note = "Event type is not used by the ledger" }, ct);
                return;
            }

            // A refund for a payment we have never seen is ambiguous: we do not know its
            // original amount or whether it succeeded. Ask the provider before applying it.
            if (paymentEvent.AmountRefunded is not null && ledger.Get(paymentEvent.Provider, paymentEvent.PaymentId) is null
                && providers.Get(paymentEvent.Provider) is { } provider
                && await provider.GetPaymentAsync(paymentEvent.PaymentId, ct) is { } truth)
            {
                ledger.Apply(ToEvent(paymentEvent.Provider, truth), now, "provider lookup");
            }

            var result = ledger.Apply(paymentEvent, now, $"event {e.EventId}");
            await store.UpdateAsync(e with { Status = InboxStatus.Processed, ProcessedAt = now, Attempts = e.Attempts + 1, LastError = null, Note = result.Note }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var attempts = e.Attempts + 1;
            var dead = attempts >= options.MaxAttempts;
            var delay = TimeSpan.FromSeconds(options.BaseRetryDelaySeconds * Math.Pow(2, attempts - 1));
            await store.UpdateAsync(e with
            {
                Status = dead ? InboxStatus.Dead : InboxStatus.Retrying,
                Attempts = attempts,
                NextAttemptAt = dead ? null : now + delay,
                LastError = ex.Message,
            }, ct);
            logger.LogWarning("Event {Provider}/{EventId} failed attempt {Attempt}: {Error}", e.Provider, e.EventId, attempts, ex.Message);
        }
    }

    private static PaymentEvent ToEvent(string provider, ProviderPayment truth) =>
        new(provider, "lookup", "provider lookup", truth.PaymentId, truth.State, truth.Amount, truth.AmountRefunded, truth.Currency);
}

/// <summary>Runs the provider sweep on a timer.</summary>
public sealed class SweepService(InboxProcessor processor, IConfiguration config, ILogger<SweepService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(config.GetValue("Sweep:IntervalMinutes", 60.0));
        var stuckAfter = TimeSpan.FromMinutes(config.GetValue("Sweep:StuckAfterMinutes", 30.0));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await processor.SweepAsync(stuckAfter, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Sweep failed");
            }
        }
    }
}
