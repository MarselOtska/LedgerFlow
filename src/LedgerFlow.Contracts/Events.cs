using System.Text.Json;

namespace LedgerFlow.Contracts;

/// <summary>
/// The message published to the broker. <see cref="EventId"/> is assigned inside the ledger transaction and
/// never changes, so every redelivery and republication carries the same identifier and consumers can deduplicate.
/// </summary>
public sealed record EventEnvelope(
    Guid EventId,
    string Type,
    int Version,
    string TenantId,
    Guid AggregateId,
    string? CorrelationId,
    DateTimeOffset OccurredAt,
    JsonElement Data);

public static class EventTypes
{
    public const string AccountCreated = "account.created";
    public const string TransferPosted = "transfer.posted";
    public const string TransferReversed = "transfer.reversed";
    public const string TransferRejected = "transfer.rejected";
    public const string ReconciliationCompleted = "reconciliation.completed";
    public const string DiscrepancyDetected = "reconciliation.discrepancy_detected";
}

// Version 1 payloads. A breaking change gets a new record and a new version number; fields are only ever added.
public sealed record AccountCreatedV1(Guid AccountId, string Currency, long OpeningBalanceMinor);

public sealed record TransferPostedV1(Guid TransferId, Guid JournalId, Guid SourceAccountId, Guid DestinationAccountId, long AmountMinor, string Currency);

public sealed record TransferReversedV1(Guid TransferId, Guid OriginalTransferId, Guid JournalId, Guid SourceAccountId, Guid DestinationAccountId, long AmountMinor, string Currency);

public sealed record TransferRejectedV1(Guid TransferId, string Code, long AmountMinor, string Currency);

public sealed record ReconciliationCompletedV1(Guid RunId, string Status, long DiscrepancyCount);

public sealed record DiscrepancyDetectedV1(Guid RunId, string Check, string EntityType, string EntityId, long? DifferenceMinor);
