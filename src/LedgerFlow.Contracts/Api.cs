namespace LedgerFlow.Contracts;

public sealed record CreateAccountRequest(string? Name, string? Currency, long OpeningBalanceMinor = 0);

public sealed record AccountResponse(
    Guid Id,
    string Name,
    string Kind,
    string Status,
    string Currency,
    string NormalSide,
    long BalanceMinor,
    long PostedDebitsMinor,
    long PostedCreditsMinor,
    long Version,
    DateTimeOffset CreatedAt);

public sealed record BalanceResponse(
    Guid AccountId,
    string Currency,
    string NormalSide,
    long BalanceMinor,
    long PostedDebitsMinor,
    long PostedCreditsMinor,
    long Version,
    DateTimeOffset AsOf);

public sealed record CreateTransferRequest(
    Guid SourceAccountId,
    Guid DestinationAccountId,
    long AmountMinor,
    string? Currency,
    string? Reference);

public sealed record ReverseTransferRequest(string? Reason);

public sealed record TransferResponse(
    Guid Id,
    string Kind,
    string Status,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    long AmountMinor,
    string Currency,
    string Reference,
    string? RejectionCode,
    Guid? ReversesTransferId,
    Guid? JournalId,
    string? TraceId,
    DateTimeOffset CreatedAt);

public sealed record TransferDetailResponse(
    TransferResponse Transfer,
    string? SourceAccountName,
    string? DestinationAccountName,
    string IdempotencyKey,
    Guid? ReversedByTransferId,
    JournalResponse? Journal,
    IReadOnlyList<TimelineEvent> Timeline);

/// <summary>A durable fact about a transfer, with the timestamp the database holds for it.</summary>
public sealed record TimelineEvent(string Stage, string Title, string? Detail, DateTimeOffset At, string State);

public sealed record PostingResponse(
    Guid Id,
    Guid JournalId,
    Guid AccountId,
    string? AccountName,
    string Direction,
    long AmountMinor,
    string Currency,
    long BalanceAfterMinor,
    long AccountVersion,
    DateTimeOffset CreatedAt);

public sealed record JournalResponse(
    Guid Id,
    Guid? TransferId,
    string Kind,
    string Description,
    DateTimeOffset CreatedAt,
    long TotalDebitsMinor,
    long TotalCreditsMinor,
    IReadOnlyList<PostingResponse> Postings);

public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record ReconciliationCheckResult(string Check, string Title, long Examined, long Discrepancies);

public sealed record DiscrepancyResponse(
    string Check,
    string EntityType,
    string EntityId,
    string? Currency,
    long? ExpectedMinor,
    long? ObservedMinor,
    long? DifferenceMinor,
    string Detail,
    string SuggestedAction,
    DateTimeOffset DetectedAt);

public sealed record ReconciliationSummary(
    Guid Id,
    string TenantId,
    string Trigger,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    string Snapshot,
    DateTimeOffset? AsOf,
    long DiscrepancyCount);

public sealed record ReconciliationResponse(
    ReconciliationSummary Run,
    IReadOnlyList<ReconciliationCheckResult> Checks,
    IReadOnlyList<DiscrepancyResponse> Discrepancies);

public sealed record ThroughputBucket(DateTimeOffset At, long Posted, long Rejected);

public sealed record LatencySummary(long Samples, double? P50Ms, double? P95Ms, double? P99Ms, int WindowSeconds);

public sealed record CurrencyTotals(string Currency, long DebitsMinor, long CreditsMinor, long CustomerBalanceMinor);

public sealed record OutboxStatus(long Pending, long DeadLettered, double? OldestPendingSeconds, DateTimeOffset? LastDispatchedAt);

public sealed record ComponentHealth(string Name, string Status, string Detail);

public sealed record OverviewResponse(
    string TenantId,
    long Accounts,
    long PostedTransfers,
    long RejectedTransfers,
    IReadOnlyList<CurrencyTotals> Totals,
    IReadOnlyList<ThroughputBucket> Throughput,
    int BucketSeconds,
    LatencySummary Latency,
    OutboxStatus Outbox,
    IReadOnlyList<ComponentHealth> Components,
    ReconciliationSummary? LastReconciliation);
