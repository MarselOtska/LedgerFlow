using LedgerFlow.Tests;
using Npgsql;

namespace LedgerFlow.IntegrationTests;

/// <summary>The database refuses broken accounting on its own, whatever the application does.</summary>
public class DatabaseRulesTests(PostgresFixture postgres)
{
    private const string OpenJournal = "SELECT ledger.open_journal($1, $2, NULL, 'opening', 'direct', now())";
    private const string AppendPosting = "SELECT ledger.append_posting(uuidv7(), $1, $2, $3, $4, 'EUR', now())";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args)
        {
            command.Parameters.AddWithValue(arg);
        }

        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string> SqlStateOfAsync(Func<Task> action) => (await Assert.ThrowsAsync<PostgresException>(action)).SqlState;

    [Theory]
    [InlineData("UPDATE ledger.account_balances SET posted_credits = posted_credits + 1")]
    [InlineData("INSERT INTO ledger.postings SELECT * FROM ledger.postings LIMIT 1")]
    [InlineData("INSERT INTO ledger.journal_entries SELECT * FROM ledger.journal_entries LIMIT 1")]
    [InlineData("INSERT INTO ledger.accounts SELECT * FROM ledger.accounts LIMIT 1")]
    [InlineData("DELETE FROM ledger.postings")]
    [InlineData("TRUNCATE ledger.postings")]
    [InlineData("UPDATE ledger.transfers SET amount_minor = 1")]
    [InlineData("SELECT ledger.rebuild_balance('00000000-0000-0000-0000-000000000000')")]
    [InlineData("CREATE TABLE ledger.anything (id int)")]
    public async Task The_service_login_cannot_write_accounting_tables_directly(string sql)
    {
        await using var ledger = new LedgerHarness(postgres);
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SqlStateOfAsync(() => ExecuteAsync(connection, sql)));
    }

    [Fact]
    public async Task A_journal_with_one_posting_cannot_commit()
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(1_000);
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var journal = Guid.CreateVersion7();
        await ExecuteAsync(connection, OpenJournal, journal, ledger.Tenant);
        await ExecuteAsync(connection, AppendPosting, journal, account, "credit", 500L);

        Assert.Equal("LF003", await SqlStateOfAsync(() => transaction.CommitAsync(Token)));
        Assert.Equal(1_000, await ledger.BalanceAsync(account));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task An_unbalanced_journal_cannot_commit()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(1_000), await ledger.OpenAccountAsync(0));
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var journal = Guid.CreateVersion7();
        await ExecuteAsync(connection, OpenJournal, journal, ledger.Tenant);
        await ExecuteAsync(connection, AppendPosting, journal, a, "debit", 500L);
        await ExecuteAsync(connection, AppendPosting, journal, b, "credit", 501L);

        Assert.Equal("LF004", await SqlStateOfAsync(() => transaction.CommitAsync(Token)));
        Assert.Equal(1_000, await ledger.BalanceAsync(a));
        Assert.Equal(0, await ledger.BalanceAsync(b));
    }

    [Fact]
    public async Task A_committed_journal_cannot_receive_more_postings()
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(1_000);
        await using var owner = NpgsqlDataSource.Create(postgres.OwnerConnectionString);
        await using var find = owner.CreateCommand("SELECT journal_id FROM ledger.postings WHERE account_id = $1");
        find.Parameters.AddWithValue(account);
        var journal = (Guid)(await find.ExecuteScalarAsync(Token))!;
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);

        Assert.Equal("LF002", await SqlStateOfAsync(() => ExecuteAsync(connection, AppendPosting, journal, account, "credit", 1L)));
    }

    [Fact]
    public async Task A_posting_cannot_touch_another_tenants_account()
    {
        await using var ledger = new LedgerHarness(postgres);
        await using var other = new LedgerHarness(postgres);
        var foreign = await other.OpenAccountAsync(1_000);
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var journal = Guid.CreateVersion7();
        await ExecuteAsync(connection, OpenJournal, journal, ledger.Tenant);

        Assert.Equal("LF002", await SqlStateOfAsync(() => ExecuteAsync(connection, AppendPosting, journal, foreign, "debit", 1L)));
    }

    [Fact]
    public async Task An_overdraft_violates_a_check_constraint_even_without_the_application_check()
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(100);
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var journal = Guid.CreateVersion7();
        await ExecuteAsync(connection, OpenJournal, journal, ledger.Tenant);

        Assert.Equal(PostgresErrorCodes.CheckViolation, await SqlStateOfAsync(() => ExecuteAsync(connection, AppendPosting, journal, account, "debit", 101L)));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    public async Task Posting_amounts_must_be_positive(long amount)
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(100);
        await using var connection = await ledger.Service.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var journal = Guid.CreateVersion7();
        await ExecuteAsync(connection, OpenJournal, journal, ledger.Tenant);

        Assert.Equal(PostgresErrorCodes.CheckViolation, await SqlStateOfAsync(() => ExecuteAsync(connection, AppendPosting, journal, account, "credit", amount)));
    }

    [Fact]
    public async Task A_posted_transfer_without_its_journal_cannot_commit()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(1_000), await ledger.OpenAccountAsync(0));
        await using var session = await ledger.Sessions.BeginAsync(Token);
        session.RecordTransfer(
            new Domain.Transfer(Guid.CreateVersion7(), ledger.Tenant, Domain.TransferKind.Transfer, Domain.TransferStatus.Posted, a, b,
                new Domain.Money(10, Domain.Currency.Eur), "no journal", null, null),
            ledger.Context(LedgerHarness.NewKey()), DateTimeOffset.UtcNow);

        Assert.Equal("LF005", await SqlStateOfAsync(() => session.CommitAsync(Token)));
        Assert.Equal(0, await ledger.RowsAsync("transfers"));
    }

    [Theory]
    [InlineData("UPDATE ledger.postings SET amount_minor = amount_minor + 1")]
    [InlineData("DELETE FROM ledger.postings")]
    [InlineData("UPDATE ledger.journal_entries SET description = 'edited'")]
    [InlineData("DELETE FROM ledger.transfers")]
    [InlineData("DELETE FROM ledger.audit_events")]
    [InlineData("TRUNCATE ledger.audit_events")]
    public async Task History_is_append_only_even_for_the_schema_owner(string sql)
    {
        await using var owner = new NpgsqlConnection(postgres.OwnerConnectionString);
        await owner.OpenAsync(Token);

        Assert.Equal("LF006", await SqlStateOfAsync(() => ExecuteAsync(owner, sql)));
    }

    [Fact]
    public async Task Migrating_twice_changes_nothing() =>
        await Infrastructure.Database.DatabaseMigrator.MigrateAsync(postgres.OwnerConnectionString, postgres.ServiceConnectionString, Token);
}
