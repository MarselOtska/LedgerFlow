using System.Data;
using System.Diagnostics;
using LedgerFlow.Application;
using LedgerFlow.Contracts;
using LedgerFlow.Domain;
using Npgsql;
using NpgsqlTypes;

namespace LedgerFlow.Infrastructure.Database;

public sealed class NpgsqlLedgerSessionFactory(NpgsqlDataSource dataSource, CurrencyCatalog currencies, LedgerMetrics metrics) : ILedgerSessionFactory
{
    public async Task<ILedgerSession> BeginAsync(CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            return new NpgsqlLedgerSession(connection, transaction, currencies, metrics);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

/// <summary>
/// One database transaction. Reads and locks run immediately. Writes are collected and sent as one batch just before
/// commit, so account locks are held for one round trip instead of one per row.
/// </summary>
internal sealed class NpgsqlLedgerSession(
    NpgsqlConnection connection, NpgsqlTransaction transaction, CurrencyCatalog currencies, LedgerMetrics metrics) : ILedgerSession
{
    private readonly NpgsqlBatch _writes = new(connection, transaction);
    private int _postings;
    private int _messages;

    public async Task<IdempotencyRecord?> ClaimIdempotencyKeyAsync(IdempotencyScope scope, string fingerprint, CancellationToken cancellationToken)
    {
        using var activity = LedgerMetrics.Activity.StartActivity("idempotency.claim");

        // While another transaction holds the same key uncommitted, this INSERT waits for it. If that one commits, the
        // conflict is real and its result is readable below. If it rolls back, this transaction becomes the owner.
        await using var claim = Command("""
            INSERT INTO ledger.idempotency_records (tenant_id, operation, key, fingerprint)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT DO NOTHING
            """, Text(scope.TenantId), Text(scope.Operation), Text(scope.Key), Text(fingerprint));
        if (await claim.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            activity?.SetTag("ledgerflow.idempotency", "claimed");
            return null;
        }

        activity?.SetTag("ledgerflow.idempotency", "replayed");
        await using var select = Command("""
            SELECT fingerprint, status_code, response_body, resource_id
            FROM ledger.idempotency_records
            WHERE tenant_id = $1 AND operation = $2 AND key = $3
            """, Text(scope.TenantId), Text(scope.Operation), Text(scope.Key));
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            // Retention purged the record between the two statements. The client can send the request again.
            throw new LedgerUnavailableException("The stored result expired while it was being read.");
        }

        return new IdempotencyRecord(
            reader.GetString(0),
            new StoredResponse(reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
    }

    public async Task<LedgerReference> EnsureLedgerAsync(string tenantId, Currency currency, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT ledger_id, funding_account_id FROM ledger.ensure_ledger($1, $2, $3)",
            Text(tenantId), Text(currency.Code), new NpgsqlParameter<int> { TypedValue = currency.MinorUnitDigits });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new LedgerReference(reader.GetGuid(0), reader.GetGuid(1))
            : throw new InvalidOperationException($"No {currency.Code} ledger for the tenant.");
    }

    public async Task<IReadOnlyDictionary<Guid, AccountSnapshot>> LockAccountsAsync(
        string tenantId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        using var activity = LedgerMetrics.Activity.StartActivity("accounts.lock");
        var started = Stopwatch.GetTimestamp();

        // Every transaction locks in account id order, so two transfers between the same accounts queue up instead of
        // deadlocking. PostgreSQL returns the row as it is after the lock was granted, not as it was before the wait.
        await using var command = Command("""
            SELECT a.id, a.kind, a.status, a.currency, b.posted_debits, b.posted_credits, b.version
            FROM ledger.account_balances b
            JOIN ledger.accounts a ON a.id = b.account_id
            WHERE b.account_id = ANY($2) AND a.tenant_id = $1
            ORDER BY b.account_id
            FOR NO KEY UPDATE OF b
            """, Text(tenantId), new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        var accounts = new Dictionary<Guid, AccountSnapshot>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                accounts[id] = new AccountSnapshot(
                    id, tenantId, Names.ParseAccountKind(reader.GetString(1)), Names.ParseAccountStatus(reader.GetString(2)),
                    CurrencyOf(reader.GetString(3)), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6));
            }
        }

        metrics.LocksAcquired(Stopwatch.GetElapsedTime(started));
        activity?.SetTag("ledgerflow.accounts.locked", accounts.Count);
        return accounts;
    }

    public async Task<Transfer?> FindTransferAsync(string tenantId, Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = Command("""
            SELECT kind, status, source_account_id, destination_account_id, amount_minor, currency, reference,
                   rejection_code, rejection_message, reverses_transfer_id
            FROM ledger.transfers
            WHERE id = $1 AND tenant_id = $2
            """, Id(transferId), Text(tenantId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new Transfer(
            transferId, tenantId, Names.ParseTransferKind(reader.GetString(0)), Names.ParseTransferStatus(reader.GetString(1)),
            reader.GetGuid(2), reader.GetGuid(3), new Money(reader.GetInt64(4), CurrencyOf(reader.GetString(5))), reader.GetString(6),
            reader.IsDBNull(7) ? null : new Rejection(reader.GetString(7), reader.GetString(8)),
            reader.IsDBNull(9) ? null : reader.GetGuid(9));
    }

    public async Task<bool> IsReversedAsync(Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT EXISTS (SELECT 1 FROM ledger.transfers WHERE reverses_transfer_id = $1 AND status = 'posted')", Id(transferId));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public void OpenAccount(NewAccount account) => Write(
        "SELECT ledger.open_account($1, $2, $3, $4, $5)",
        Id(account.Id), Id(account.LedgerId), Text(account.TenantId), Text(account.Name), At(account.CreatedAt));

    public void RecordTransfer(Transfer transfer, CommandContext context, DateTimeOffset createdAt) => Write("""
        INSERT INTO ledger.transfers (id, tenant_id, kind, status, source_account_id, destination_account_id, amount_minor, currency,
            reference, rejection_code, rejection_message, reverses_transfer_id, idempotency_key, trace_id, created_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
        """,
        Id(transfer.Id), Text(transfer.TenantId), Text(Names.Of(transfer.Kind)), Text(Names.Of(transfer.Status)),
        Id(transfer.SourceAccountId), Id(transfer.DestinationAccountId), Number(transfer.Amount.MinorUnits), Text(transfer.Amount.Currency.Code),
        Text(transfer.Reference), Text(transfer.Rejection?.Code), Text(transfer.Rejection?.Message), Id(transfer.ReversesTransferId),
        Text(context.IdempotencyKey), Text(context.TraceId), At(createdAt));

    public void PostJournal(JournalEntry journal, string tenantId, Guid? transferId, DateTimeOffset createdAt)
    {
        Write("SELECT ledger.open_journal($1, $2, $3, $4, $5, $6)",
            Id(journal.Id), Text(tenantId), Id(transferId), Text(Names.Of(journal.Kind)), Text(journal.Description), At(createdAt));
        foreach (var posting in journal.Postings)
        {
            Write("SELECT ledger.append_posting($1, $2, $3, $4, $5, $6, $7)",
                Id(posting.Id), Id(journal.Id), Id(posting.AccountId), Text(Names.Of(posting.Direction)),
                Number(posting.Amount.MinorUnits), Text(posting.Amount.Currency.Code), At(createdAt));
            _postings++;
        }
    }

    public void Enqueue(EventEnvelope message, string? traceParent)
    {
        Write("""
            INSERT INTO ledger.outbox_messages (id, tenant_id, type, version, aggregate_id, routing_key, payload, correlation_id,
                trace_parent, created_at, next_attempt_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10)
            """,
            Id(message.EventId), Text(message.TenantId), Text(message.Type), new NpgsqlParameter<int> { TypedValue = message.Version },
            Id(message.AggregateId), Text($"{message.Type}.v{message.Version}"),
            Text(System.Text.Json.JsonSerializer.Serialize(message, LedgerJson.Options)),
            Text(message.CorrelationId), Text(traceParent), At(message.OccurredAt));
        _messages++;
    }

    public void AppendAudit(AuditEntry entry) => Write("""
        INSERT INTO ledger.audit_events (id, tenant_id, actor, action, entity_type, entity_id, trace_id, at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
        """,
        Id(Guid.CreateVersion7(entry.At)), Text(entry.TenantId), Text(entry.Actor), Text(entry.Action), Text(entry.EntityType),
        Id(entry.EntityId), Text(entry.TraceId), At(entry.At));

    public void CompleteIdempotencyKey(IdempotencyScope scope, StoredResponse response) => Write("""
        UPDATE ledger.idempotency_records
        SET status_code = $4, response_body = $5, resource_id = $6, completed_at = now()
        WHERE tenant_id = $1 AND operation = $2 AND key = $3
        """,
        Text(scope.TenantId), Text(scope.Operation), Text(scope.Key), new NpgsqlParameter<int> { TypedValue = response.StatusCode },
        Text(response.Body), Id(response.ResourceId));

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_writes.BatchCommands.Count > 0)
        {
            using var activity = LedgerMetrics.Activity.StartActivity("ledger.write");
            activity?.SetTag("ledgerflow.postings", _postings);
            activity?.SetTag("ledgerflow.outbox.messages", _messages);
            await _writes.ExecuteNonQueryAsync(cancellationToken);
        }

        // From here the outcome belongs to PostgreSQL. Cancelling would only hide it, so the commit is not cancellable.
        using var commit = LedgerMetrics.Activity.StartActivity("ledger.commit");
        await transaction.CommitAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        // Disposing a transaction that was not committed rolls it back.
        await _writes.DisposeAsync();
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }

    private Currency CurrencyOf(string code) =>
        currencies.Find(code) ?? throw new InvalidOperationException($"Currency {code} is in the database but not in the configuration.");

#pragma warning disable CA2100 // Every caller passes a constant statement; values are always parameters.
    private NpgsqlCommand Command(string sql, params ReadOnlySpan<NpgsqlParameter> parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private void Write(string sql, params ReadOnlySpan<NpgsqlParameter> parameters)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        _writes.BatchCommands.Add(command);
    }
#pragma warning restore CA2100

    private static NpgsqlParameter Text(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Id(Guid? value) => new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter<long> Number(long value) => new() { TypedValue = value };

    private static NpgsqlParameter At(DateTimeOffset value) => new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = value };
}
