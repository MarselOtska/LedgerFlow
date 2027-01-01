using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LedgerFlow.Application;

/// <summary>
/// Metric labels are limited to small fixed sets (operation, outcome, reason). Account and transfer ids
/// belong in traces, never in labels.
/// </summary>
public sealed class LedgerMetrics : IDisposable
{
    public const string MeterName = "LedgerFlow";

    public static readonly ActivitySource Activity = new("LedgerFlow");

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _transfers;
    private readonly Histogram<double> _transferDuration;
    private readonly Counter<long> _replays;
    private readonly Histogram<double> _lockWait;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _published;
    private readonly Counter<long> _publishFailures;
    private readonly Histogram<double> _consumerDuration;
    private readonly Counter<long> _consumed;
    private readonly Gauge<long> _discrepancies;
    private readonly Gauge<long> _outboxPending;
    private readonly Gauge<double> _outboxAge;

    public LedgerMetrics()
    {
        _transfers = _meter.CreateCounter<long>("ledgerflow.transfers", "{transfer}", "Transfer decisions by outcome");
        _transferDuration = _meter.CreateHistogram("ledgerflow.transfer.duration", "s", "Time to decide and commit a transfer", advice: Buckets);
        _replays = _meter.CreateCounter<long>("ledgerflow.idempotency.replays", "{request}", "Requests answered from a stored response");
        _lockWait = _meter.CreateHistogram("ledgerflow.lock.wait", "s", "Time spent acquiring account balance locks", advice: Buckets);
        _retries = _meter.CreateCounter<long>("ledgerflow.transaction.retries", "{retry}", "Transactions started again, by cause");
        _published = _meter.CreateCounter<long>("ledgerflow.outbox.published", "{message}", "Messages confirmed by the broker");
        _publishFailures = _meter.CreateCounter<long>("ledgerflow.outbox.publish_failures", "{message}", "Failed publish attempts by cause");
        _consumerDuration = _meter.CreateHistogram("ledgerflow.consumer.duration", "s", "Time to handle one delivery", advice: Buckets);
        _consumed = _meter.CreateCounter<long>("ledgerflow.consumer.deliveries", "{message}", "Deliveries by result");
        _discrepancies = _meter.CreateGauge<long>("ledgerflow.reconciliation.discrepancies", "{discrepancy}", "Discrepancies found by the latest run");
        _outboxPending = _meter.CreateGauge<long>("ledgerflow.outbox.pending", "{message}", "Committed messages not yet confirmed by the broker");
        _outboxAge = _meter.CreateGauge<double>("ledgerflow.outbox.oldest_age", "s", "Age of the oldest pending message");
    }

    private static InstrumentAdvice<double> Buckets { get; } = new()
    {
        HistogramBucketBoundaries = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
    };

    public LatencyWindow TransferLatency { get; } = new();

    public void TransferDecided(string outcome, string reason, TimeSpan duration)
    {
        _transfers.Add(1, new("outcome", outcome), new("reason", reason));
        _transferDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));
        TransferLatency.Record(duration);
    }

    public void IdempotentReplay(string operation) => _replays.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public void LocksAcquired(TimeSpan wait) => _lockWait.Record(wait.TotalSeconds);

    public void TransactionRetried(string cause) => _retries.Add(1, new KeyValuePair<string, object?>("cause", cause));

    public void Published() => _published.Add(1);

    public void PublishFailed(string cause) => _publishFailures.Add(1, new KeyValuePair<string, object?>("cause", cause));

    public void Consumed(string result, TimeSpan duration)
    {
        _consumed.Add(1, new KeyValuePair<string, object?>("result", result));
        _consumerDuration.Record(duration.TotalSeconds);
    }

    public void Reconciled(long discrepancies) => _discrepancies.Record(discrepancies);

    public void OutboxObserved(long pending, double oldestSeconds)
    {
        _outboxPending.Record(pending);
        _outboxAge.Record(oldestSeconds);
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>Durations of recent transfers handled by this process, for the overview page. Prometheus keeps the history.</summary>
public sealed class LatencyWindow
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private const int Capacity = 20_000;

    private readonly Lock _gate = new();
    private readonly Queue<(long At, double Milliseconds)> _samples = new();

    public void Record(TimeSpan duration)
    {
        lock (_gate)
        {
            Trim();
            if (_samples.Count == Capacity)
            {
                _samples.Dequeue();
            }

            _samples.Enqueue((Stopwatch.GetTimestamp(), duration.TotalMilliseconds));
        }
    }

    public (long Samples, double? P50, double? P95, double? P99) Summarize()
    {
        double[] sorted;
        lock (_gate)
        {
            Trim();
            sorted = [.. _samples.Select(s => s.Milliseconds)];
        }

        Array.Sort(sorted);
        return (sorted.Length, At(0.50), At(0.95), At(0.99));

        double? At(double quantile) => sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(quantile * sorted.Length) - 1];
    }

    private void Trim()
    {
        while (_samples.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At) > Window)
        {
            _samples.Dequeue();
        }
    }
}
