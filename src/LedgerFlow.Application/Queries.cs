using LedgerFlow.Contracts;

namespace LedgerFlow.Application;

public sealed record PageRequest(int Limit, string? Cursor);

public interface ILedgerQueries
{
    Task<Page<AccountResponse>> AccountsAsync(string tenantId, string? search, PageRequest page, CancellationToken cancellationToken);

    Task<AccountResponse?> AccountAsync(string tenantId, Guid id, CancellationToken cancellationToken);

    Task<Page<PostingResponse>?> PostingsAsync(string tenantId, Guid accountId, PageRequest page, CancellationToken cancellationToken);

    Task<Page<TransferResponse>> TransfersAsync(string tenantId, string? status, PageRequest page, CancellationToken cancellationToken);

    Task<TransferDetailResponse?> TransferAsync(string tenantId, Guid id, CancellationToken cancellationToken);

    Task<Page<JournalResponse>> JournalsAsync(string tenantId, PageRequest page, CancellationToken cancellationToken);

    Task<JournalResponse?> JournalAsync(string tenantId, Guid id, CancellationToken cancellationToken);

    Task<OverviewResponse> OverviewAsync(string tenantId, CancellationToken cancellationToken);

    Task<Page<ReconciliationSummary>> ReconciliationsAsync(string tenantId, PageRequest page, CancellationToken cancellationToken);

    Task<ReconciliationResponse?> ReconciliationAsync(string tenantId, Guid id, CancellationToken cancellationToken);
}

public interface IReconciler
{
    /// <summary>
    /// Compares the ledger with everything derived from it, inside one read-only snapshot. Never repairs anything.
    /// With <paramref name="asOf"/>, checks the history up to that moment instead of the current balances.
    /// </summary>
    Task<ReconciliationResponse> RunAsync(string tenantId, string trigger, DateTimeOffset? asOf, CancellationToken cancellationToken);
}
