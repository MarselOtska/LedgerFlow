using LedgerFlow.Application;
using LedgerFlow.Domain;
using LedgerFlow.Tests;
using Npgsql;

namespace LedgerFlow.IntegrationTests;

/// <summary>Failures on either side of COMMIT, injected through the same seam the Failure Lab uses.</summary>
public class CrashTests(PostgresFixture postgres)
{
    private sealed class SimulatedCrashException : Exception;

    private sealed class FaultySessions(ILedgerSessionFactory inner) : ILedgerSessionFactory
    {
        public Func<Exception>? BeforeCommit { get; set; }

        /// <summary>Taken once, so the retry that follows is healthy.</summary>
        public Func<Exception>? AfterCommitOnce { get; set; }

        public async Task<ILedgerSession> BeginAsync(CancellationToken cancellationToken) =>
            new FaultySession(await inner.BeginAsync(cancellationToken), this);
    }

    private sealed class FaultySession(ILedgerSession inner, FaultySessions faults) : ILedgerSession
    {
        public Task<IdempotencyRecord?> ClaimIdempotencyKeyAsync(IdempotencyScope scope, string fingerprint, CancellationToken cancellationToken) =>
            inner.ClaimIdempotencyKeyAsync(scope, fingerprint, cancellationToken);

        public Task<LedgerReference> EnsureLedgerAsync(string tenantId, Currency currency, CancellationToken cancellationToken) =>
            inner.EnsureLedgerAsync(tenantId, currency, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, AccountSnapshot>> LockAccountsAsync(string tenantId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            inner.LockAccountsAsync(tenantId, accountIds, cancellationToken);

        public Task<Transfer?> FindTransferAsync(string tenantId, Guid transferId, CancellationToken cancellationToken) =>
            inner.FindTransferAsync(tenantId, transferId, cancellationToken);

        public Task<bool> IsReversedAsync(Guid transferId, CancellationToken cancellationToken) => inner.IsReversedAsync(transferId, cancellationToken);

        public void OpenAccount(NewAccount account) => inner.OpenAccount(account);

        public void RecordTransfer(Transfer transfer, CommandContext context, DateTimeOffset createdAt) => inner.RecordTransfer(transfer, context, createdAt);

        public void PostJournal(JournalEntry journal, string tenantId, Guid? transferId, DateTimeOffset createdAt) =>
            inner.PostJournal(journal, tenantId, transferId, createdAt);

        public void Enqueue(Contracts.EventEnvelope message, string? traceParent) => inner.Enqueue(message, traceParent);

        public void AppendAudit(AuditEntry entry) => inner.AppendAudit(entry);

        public void CompleteIdempotencyKey(IdempotencyScope scope, StoredResponse response) => inner.CompleteIdempotencyKey(scope, response);

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            if (faults.BeforeCommit is { } before)
            {
                throw before();
            }

            await inner.CommitAsync(cancellationToken);
            if (faults.AfterCommitOnce is { } after)
            {
                faults.AfterCommitOnce = null;
                throw after();
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private (LedgerHarness Ledger, Func<FaultySessions> Faults) Create()
    {
        FaultySessions? faults = null;
        var ledger = new LedgerHarness(postgres, inner => faults = new FaultySessions(inner));
        return (ledger, () => faults!);
    }

    [Fact]
    public async Task A_crash_before_commit_leaves_nothing_behind_and_frees_the_key()
    {
        var (ledger, faults) = Create();
        await using var _ = ledger;
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var outboxBefore = await ledger.RowsAsync("outbox_messages");
        var key = LedgerHarness.NewKey();

        faults().BeforeCommit = () => new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => ledger.TransferAsync(a, b, 40, key));

        Assert.Equal(0, await ledger.RowsAsync("transfers"));
        Assert.Equal(0, await ledger.RowsAsync("idempotency_records", $"key = '{key}'"));
        Assert.Equal(outboxBefore, await ledger.RowsAsync("outbox_messages"));
        Assert.Equal(100, await ledger.BalanceAsync(a));

        faults().BeforeCommit = null;
        Assert.Equal((201, false), await ledger.TransferAsync(a, b, 40, key) is var retry ? (retry.StatusCode, retry.Replayed) : default);
        await ledger.AssertLedgerIsSoundAsync();
    }

    /// <summary>The question the project exists to answer.</summary>
    [Fact]
    public async Task A_crash_after_commit_is_recovered_by_a_retry_that_returns_the_original_transfer()
    {
        var (ledger, faults) = Create();
        await using var _ = ledger;
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();

        faults().AfterCommitOnce = () => new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => ledger.TransferAsync(a, b, 40, key));
        Assert.Equal(60, await ledger.BalanceAsync(a));

        var retry = await ledger.TransferAsync(a, b, 40, key);

        Assert.Equal((201, true), (retry.StatusCode, retry.Replayed));
        Assert.Equal(1, await ledger.RowsAsync("transfers", $"id = '{retry.ResourceId}'"));
        Assert.Equal(1, await ledger.RowsAsync("transfers"));
        Assert.Equal((60L, 40L), (await ledger.BalanceAsync(a), await ledger.BalanceAsync(b)));
        await ledger.AssertLedgerIsSoundAsync();
    }

    /// <summary>The server cannot tell whether COMMIT happened. Its own retry must find out through the key.</summary>
    [Fact]
    public async Task A_connection_lost_during_commit_is_resolved_inside_the_server()
    {
        var (ledger, faults) = Create();
        await using var _ = ledger;
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));

        faults().AfterCommitOnce = () => new NpgsqlException("connection lost", new IOException("reset by peer"));
        var result = await ledger.TransferAsync(a, b, 40);

        Assert.Equal((201, true), (result.StatusCode, result.Replayed));
        Assert.Equal(1, await ledger.RowsAsync("transfers"));
        Assert.Equal(60, await ledger.BalanceAsync(a));
    }

    [Fact]
    public async Task A_cancelled_request_commits_nothing()
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(100);
        using var cancelled = new CancellationTokenSource();
        await using (var session = await ledger.Sessions.BeginAsync(cancelled.Token))
        {
            await session.LockAccountsAsync(ledger.Tenant, [account], cancelled.Token);
            session.AppendAudit(new AuditEntry(ledger.Tenant, "tests", "cancelled", "account", account, null, DateTimeOffset.UtcNow));
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CommitAsync(cancelled.Token));
        }

        Assert.Equal(0, await ledger.RowsAsync("audit_events", "action = 'cancelled'"));
    }
}
