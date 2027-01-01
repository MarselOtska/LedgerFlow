namespace LedgerFlow.Infrastructure.Database;

// Table shapes for migrations and read queries. Writes to the ledger never go through these types: the
// application role has no INSERT or UPDATE privilege on accounts, balances, journals or postings.

public sealed class LedgerRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Currency { get; init; }
    public int MinorUnitDigits { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class AccountRow
{
    public Guid Id { get; init; }
    public Guid LedgerId { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public required string Currency { get; init; }
    public required string NormalSide { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public AccountBalanceRow Balance { get; init; } = null!;
}

public sealed class AccountBalanceRow
{
    public Guid AccountId { get; init; }
    public long PostedDebits { get; init; }
    public long PostedCredits { get; init; }
    public required string NormalSide { get; init; }
    public bool AllowNegative { get; init; }
    public long Version { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed class TransferRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public Guid SourceAccountId { get; init; }
    public Guid DestinationAccountId { get; init; }
    public long AmountMinor { get; init; }
    public required string Currency { get; init; }
    public required string Reference { get; init; }
    public string? RejectionCode { get; init; }
    public string? RejectionMessage { get; init; }
    public Guid? ReversesTransferId { get; init; }
    public required string IdempotencyKey { get; init; }
    public string? TraceId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public JournalEntryRow? Journal { get; init; }
}

public sealed class JournalEntryRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public Guid? TransferId { get; init; }
    public required string Kind { get; init; }
    public required string Description { get; init; }
    public ulong PostedXid { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public List<PostingRow> Postings { get; init; } = [];
}

public sealed class PostingRow
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid AccountId { get; init; }
    public required string Direction { get; init; }
    public long AmountMinor { get; init; }
    public required string Currency { get; init; }
    public long AccountVersion { get; init; }
    public long BalanceAfter { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public AccountRow Account { get; init; } = null!;
}

public sealed class IdempotencyRecordRow
{
    public required string TenantId { get; init; }
    public required string Operation { get; init; }
    public required string Key { get; init; }
    public required string Fingerprint { get; init; }
    public int? StatusCode { get; init; }
    public string? ResponseBody { get; init; }
    public Guid? ResourceId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed class OutboxMessageRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Type { get; init; }
    public int Version { get; init; }
    public Guid AggregateId { get; init; }
    public required string RoutingKey { get; init; }
    public required string Payload { get; init; }
    public string? CorrelationId { get; init; }
    public string? TraceParent { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset NextAttemptAt { get; init; }
    public DateTimeOffset? LockedUntil { get; init; }
    public DateTimeOffset? DispatchedAt { get; init; }
    public DateTimeOffset? DeadLetteredAt { get; init; }
    public string? LastError { get; init; }
    public int PublishCount { get; init; }
}

public sealed class InboxMessageRow
{
    public required string Consumer { get; init; }
    public Guid EventId { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public DateTimeOffset ProcessedAt { get; init; }
    public int Deliveries { get; init; }
}

public sealed class ReportingActivityRow
{
    public required string TenantId { get; init; }
    public DateOnly Day { get; init; }
    public required string Currency { get; init; }
    public long PostedCount { get; init; }
    public long PostedMinor { get; init; }
    public long ReversedCount { get; init; }
    public long RejectedCount { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed class ReconciliationRunRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Trigger { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public required string Snapshot { get; init; }
    public DateTimeOffset? AsOf { get; init; }
    public long DiscrepancyCount { get; init; }
    public required string Checks { get; init; }
    public List<ReconciliationDiscrepancyRow> Discrepancies { get; init; } = [];
}

public sealed class ReconciliationDiscrepancyRow
{
    public Guid Id { get; init; }
    public Guid RunId { get; init; }
    public required string Check { get; init; }
    public required string EntityType { get; init; }
    public required string EntityId { get; init; }
    public string? Currency { get; init; }
    public long? ExpectedMinor { get; init; }
    public long? ObservedMinor { get; init; }
    public long? DifferenceMinor { get; init; }
    public required string Detail { get; init; }
    public required string SuggestedAction { get; init; }
    public DateTimeOffset DetectedAt { get; init; }
}

public sealed class AuditEventRow
{
    public Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Actor { get; init; }
    public required string Action { get; init; }
    public required string EntityType { get; init; }
    public Guid EntityId { get; init; }
    public string? TraceId { get; init; }
    public DateTimeOffset At { get; init; }
}

public sealed class WorkerHeartbeatRow
{
    public required string WorkerId { get; init; }
    public required string BrokerStatus { get; init; }
    public required string Detail { get; init; }
    public DateTimeOffset BeatAt { get; init; }
}
