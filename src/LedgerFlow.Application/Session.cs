using LedgerFlow.Contracts;
using LedgerFlow.Domain;

namespace LedgerFlow.Application;

public sealed record IdempotencyScope(string TenantId, string Operation, string Key);

public sealed record StoredResponse(int StatusCode, string Body, Guid? ResourceId);

public sealed record IdempotencyRecord(string Fingerprint, StoredResponse Response);

public sealed record LedgerReference(Guid LedgerId, Guid FundingAccountId);

public sealed record NewAccount(Guid Id, Guid LedgerId, string TenantId, string Name, Currency Currency, DateTimeOffset CreatedAt);

public sealed record AuditEntry(string TenantId, string Actor, string Action, string EntityType, Guid EntityId, string? TraceId, DateTimeOffset At);

/// <summary>
/// One database transaction. Reads and locks run immediately; writes are buffered and sent in a single
/// round trip by <see cref="CommitAsync"/>, so account locks are held for as short a time as possible.
/// Disposing without committing rolls everything back.
/// </summary>
public interface ILedgerSession : IAsyncDisposable
{
    /// <summary>
    /// Inserts the key, or returns the committed record that already owns it. While another transaction holds
    /// the same key this call waits for that transaction to commit or roll back.
    /// </summary>
    Task<IdempotencyRecord?> ClaimIdempotencyKeyAsync(IdempotencyScope scope, string fingerprint, CancellationToken cancellationToken);

    Task<LedgerReference> EnsureLedgerAsync(string tenantId, Currency currency, CancellationToken cancellationToken);

    /// <summary>Locks balance rows in ascending account id order and returns the state as of the lock.</summary>
    Task<IReadOnlyDictionary<Guid, AccountSnapshot>> LockAccountsAsync(string tenantId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    Task<Transfer?> FindTransferAsync(string tenantId, Guid transferId, CancellationToken cancellationToken);

    /// <summary>Only meaningful after the original transfer's accounts are locked.</summary>
    Task<bool> IsReversedAsync(Guid transferId, CancellationToken cancellationToken);

    void OpenAccount(NewAccount account);

    void RecordTransfer(Transfer transfer, CommandContext context, DateTimeOffset createdAt);

    void PostJournal(JournalEntry journal, string tenantId, Guid? transferId, DateTimeOffset createdAt);

    void Enqueue(EventEnvelope message, string? traceParent);

    void AppendAudit(AuditEntry entry);

    void CompleteIdempotencyKey(IdempotencyScope scope, StoredResponse response);

    Task CommitAsync(CancellationToken cancellationToken);
}

public interface ILedgerSessionFactory
{
    Task<ILedgerSession> BeginAsync(CancellationToken cancellationToken);
}

public interface ITransactionRunner
{
    /// <summary>
    /// Runs the work in a transaction and commits it. The work may run more than once: deadlocks, serialization
    /// failures and lost connections start again from the beginning with a new transaction.
    /// </summary>
    Task<T> RunAsync<T>(Func<ILedgerSession, CancellationToken, Task<T>> work, CancellationToken cancellationToken);
}
