using System.Text.Json;
using LedgerFlow.Application;
using LedgerFlow.Contracts;
using LedgerFlow.Domain;
using LedgerFlow.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LedgerFlow.Tests;

/// <summary>The real handlers on the real database, under a tenant no other test uses.</summary>
public sealed class LedgerHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly NpgsqlDataSource _owner;

    public LedgerHarness(PostgresFixture postgres, Func<ILedgerSessionFactory, ILedgerSessionFactory>? decorate = null)
    {
        ArgumentNullException.ThrowIfNull(postgres);
        var services = new ServiceCollection().AddLogging();
        services.AddLedger(postgres.ServiceConnectionString, "ledgerflow-tests", [Currency.Eur, new Currency("JPY", 0)]);
        if (decorate is not null)
        {
            services.AddSingleton<ILedgerSessionFactory>(p =>
                decorate(ActivatorUtilities.CreateInstance<Infrastructure.Database.NpgsqlLedgerSessionFactory>(p)));
        }

        _services = services.BuildServiceProvider();
        _owner = NpgsqlDataSource.Create(postgres.OwnerConnectionString);
    }

    public string Tenant { get; } = $"test-{Guid.NewGuid():N}";

    public NpgsqlDataSource Service => _services.GetRequiredService<NpgsqlDataSource>();

    public ILedgerSessionFactory Sessions => _services.GetRequiredService<ILedgerSessionFactory>();

    private TransferHandler Transfers => _services.GetRequiredService<TransferHandler>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async Task<Guid> OpenAccountAsync(long openingMinor, string currency = "EUR")
    {
        var result = await _services.GetRequiredService<CreateAccountHandler>()
            .HandleAsync(Context(NewKey()), new CreateAccountRequest("Test account", currency, openingMinor), Token);
        Assert.Equal(201, result.StatusCode);
        return result.ResourceId!.Value;
    }

    public Task<CommandResult> TransferAsync(Guid source, Guid destination, long amountMinor, string? key = null, string? tenant = null) =>
        Transfers.CreateAsync(Context(key ?? NewKey(), tenant), new CreateTransferRequest(source, destination, amountMinor, "EUR", "test"), Token);

    public Task<CommandResult> ReverseAsync(Guid transferId, string? key = null) =>
        Transfers.ReverseAsync(Context(key ?? NewKey()), transferId, new ReverseTransferRequest(null), Token);

    public CommandContext Context(string key, string? tenant = null) => new(new Caller("tests", tenant ?? Tenant, IsOperator: false), key, null, null);

    public static string NewKey() => Guid.NewGuid().ToString("N");

    public static string CodeOf(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.Deserialize<Problem>(result.Body, LedgerJson.Options)!.Code;
    }

    public Task<long> BalanceAsync(Guid account) => CountAsync(
        "SELECT posted_credits - posted_debits FROM ledger.account_balances WHERE account_id = $1", account);

    /// <summary>Reads one number as the schema owner, so a missing privilege cannot make a check pass.</summary>
    public async Task<long> CountAsync(string sql, params object[] args)
    {
        await using var command = _owner.CreateCommand(sql);
        foreach (var arg in args)
        {
            command.Parameters.AddWithValue(arg);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(Token), System.Globalization.CultureInfo.InvariantCulture);
    }

    public Task<long> RowsAsync(string table, string where = "true") =>
        CountAsync($"SELECT count(*) FROM ledger.{table} WHERE tenant_id = $1 AND {where}", Tenant);

    /// <summary>The invariants that must hold after any test, computed from the postings alone.</summary>
    public async Task AssertLedgerIsSoundAsync()
    {
        Assert.Equal(0, await CountAsync("""
            SELECT count(*) FROM (
                SELECT 1 FROM ledger.journal_entries j LEFT JOIN ledger.postings p ON p.journal_id = j.id
                WHERE j.tenant_id = $1
                GROUP BY j.id
                HAVING count(p.id) < 2 OR sum(CASE p.direction WHEN 'debit' THEN p.amount_minor ELSE -p.amount_minor END) <> 0) unbalanced
            """, Tenant));
        Assert.Equal(0, await CountAsync("""
            SELECT count(*) FROM ledger.accounts a
            JOIN ledger.account_balances b ON b.account_id = a.id
            LEFT JOIN LATERAL (
                SELECT coalesce(sum(amount_minor) FILTER (WHERE direction = 'debit'), 0) AS debits,
                       coalesce(sum(amount_minor) FILTER (WHERE direction = 'credit'), 0) AS credits,
                       count(*) AS postings, coalesce(max(account_version), 0) AS version
                FROM ledger.postings WHERE account_id = a.id) h ON true
            WHERE a.tenant_id = $1
              AND (b.posted_debits, b.posted_credits, b.version, b.version) IS DISTINCT FROM (h.debits, h.credits, h.postings, h.version)
            """, Tenant));
        Assert.Equal(0, await CountAsync("""
            SELECT count(*) FROM ledger.accounts a JOIN ledger.account_balances b ON b.account_id = a.id
            WHERE a.tenant_id = $1 AND a.kind = 'customer' AND b.posted_credits < b.posted_debits
            """, Tenant));
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _owner.DisposeAsync();
    }
}
