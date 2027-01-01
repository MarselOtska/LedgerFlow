using LedgerFlow.Application;
using LedgerFlow.Domain;
using LedgerFlow.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LedgerFlow.ConcurrencyTests;

/// <summary>Every test here fails if the row locks, the lock order or the key claim are removed.</summary>
public class ConcurrentTransferTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Starts all calls from the same gate, so they reach the database together.</summary>
    private static async Task<T[]> TogetherAsync<T>(int count, Func<int, Task<T>> call)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(async i =>
        {
            await gate.Task;
            return await call(i);
        }).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    /// <summary>
    /// What the API tells a client to do with a 503: send the same request again with the same key. Under this much load
    /// some requests time out waiting for a connection or a lock, and no money may move twice because of it.
    /// </summary>
    private static async Task<CommandResult> PersistentlyAsync(Func<string, Task<CommandResult>> send, string? key = null)
    {
        key ??= LedgerHarness.NewKey();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await send(key);
            }
            catch (LedgerUnavailableException) when (attempt < 20)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"unavailable, attempt {attempt}");
            }
        }
    }

    [Fact]
    public async Task One_hundred_requests_with_one_key_make_one_transfer()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100_000), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();

        var results = await TogetherAsync(100, _ => PersistentlyAsync(k => ledger.TransferAsync(a, b, 25_000, k), key));

        Assert.Single(results, r => !r.Replayed);
        Assert.Single(results.Select(r => (r.StatusCode, r.Body)).Distinct());
        Assert.Equal(1, await ledger.RowsAsync("transfers"));
        Assert.Equal(1, await ledger.RowsAsync("journal_entries", "transfer_id IS NOT NULL"));
        Assert.Equal(1, await ledger.RowsAsync("outbox_messages", "type = 'transfer.posted'"));
        Assert.Equal(75_000, await ledger.BalanceAsync(a));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task One_hundred_transfers_of_10_from_an_account_with_100_give_ten_successes()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (hot, sink) = (await ledger.OpenAccountAsync(10_000), await ledger.OpenAccountAsync(0));

        var results = await TogetherAsync(100, _ => PersistentlyAsync(k => ledger.TransferAsync(hot, sink, 1_000, k)));

        Assert.Equal(10, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal(TransferRules.InsufficientFunds, LedgerHarness.CodeOf(r)));
        Assert.Equal((0L, 10_000L), (await ledger.BalanceAsync(hot), await ledger.BalanceAsync(sink)));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task Opposite_transfers_between_two_accounts_lose_no_update()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100_000), await ledger.OpenAccountAsync(100_000));

        var results = await TogetherAsync(100, i => PersistentlyAsync(k =>
            i % 2 == 0 ? ledger.TransferAsync(a, b, 300, k) : ledger.TransferAsync(b, a, 100, k)));

        Assert.All(results, r => Assert.True(r.IsSuccess));
        Assert.Equal((90_000L, 110_000L), (await ledger.BalanceAsync(a), await ledger.BalanceAsync(b)));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task Random_transfers_and_reversals_over_eight_accounts_conserve_money()
    {
        await using var ledger = new LedgerHarness(postgres);
        var accounts = new Guid[8];
        for (var i = 0; i < accounts.Length; i++)
        {
            accounts[i] = await ledger.OpenAccountAsync(10_000);
        }

        var seed = Environment.TickCount;
        TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}");
        var random = new Random(seed);
        var plan = Enumerable.Range(0, 400).Select(_ =>
        {
            var from = random.Next(8);
            return (From: accounts[from], To: accounts[(from + random.Next(1, 8)) % 8], Amount: random.Next(1, 4_000), Reverse: random.Next(4) == 0);
        }).ToArray();

        await TogetherAsync(plan.Length, async i =>
        {
            var result = await PersistentlyAsync(k => ledger.TransferAsync(plan[i].From, plan[i].To, plan[i].Amount, k));
            return plan[i].Reverse && result.IsSuccess ? await PersistentlyAsync(k => ledger.ReverseAsync(result.ResourceId!.Value, k)) : result;
        });

        Assert.Equal(80_000, await ledger.CountAsync("""
            SELECT sum(b.posted_credits - b.posted_debits)::bigint FROM ledger.accounts a JOIN ledger.account_balances b ON b.account_id = a.id
            WHERE a.tenant_id = $1 AND a.kind = 'customer'
            """, ledger.Tenant));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task Competing_reversals_post_once()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(1_000));
        var original = (await ledger.TransferAsync(a, b, 100)).ResourceId!.Value;

        var results = await TogetherAsync(20, _ => PersistentlyAsync(k => ledger.ReverseAsync(original, k)));

        Assert.Single(results, r => r.IsSuccess);
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal(TransferRules.AlreadyReversed, LedgerHarness.CodeOf(r)));
        Assert.Equal((100L, 1_000L), (await ledger.BalanceAsync(a), await ledger.BalanceAsync(b)));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task The_first_accounts_of_a_tenant_share_one_ledger()
    {
        await using var ledger = new LedgerHarness(postgres);

        await TogetherAsync(20, _ => ledger.OpenAccountAsync(100));

        Assert.Equal(1, await ledger.RowsAsync("ledgers"));
        Assert.Equal(1, await ledger.RowsAsync("accounts", "kind = 'system_funding'"));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task When_the_owner_of_a_key_rolls_back_the_waiting_request_takes_over()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();
        var owner = await ledger.Sessions.BeginAsync(Token);
        Assert.Null(await owner.ClaimIdempotencyKeyAsync(new IdempotencyScope(ledger.Tenant, TransferHandler.CreateOperation, key), "other", Token));

        var waiting = ledger.TransferAsync(a, b, 40, key);
        await WaitForBlockedSessionAsync(ledger);
        Assert.False(waiting.IsCompleted);
        await owner.DisposeAsync();
        var result = await waiting;

        Assert.Equal((201, false), (result.StatusCode, result.Replayed));
        Assert.Equal(60, await ledger.BalanceAsync(a));
    }

    /// <summary>The application locks in id order, so it cannot deadlock with itself. Two sessions that lock in opposite order can.</summary>
    [Fact]
    public async Task A_deadlock_is_retried_until_both_units_of_work_commit()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(100));
        using var metrics = new LedgerMetrics();
        var runner = new Infrastructure.Database.TransactionRunner(ledger.Sessions, metrics, NullLogger<Infrastructure.Database.TransactionRunner>.Instance);
        using var bothHoldOne = new Barrier(2);
        var attempts = 0;

        async Task<bool> LockAsync(Guid first, Guid second) => await runner.RunAsync(async (session, token) =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            await session.LockAccountsAsync(ledger.Tenant, [first], token);
            if (attempt <= 2)
            {
                await Task.Run(() => bothHoldOne.SignalAndWait(token), token);
            }

            await session.LockAccountsAsync(ledger.Tenant, [second], token);
            return true;
        }, Token);

        await Task.WhenAll(LockAsync(a, b), LockAsync(b, a));

        Assert.True(attempts >= 3, $"expected a retry, saw {attempts} attempts");
    }

    [Fact]
    public async Task An_account_locked_for_too_long_is_reported_as_unavailable_and_the_key_stays_usable()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();

        await using (var holder = new NpgsqlConnection(postgres.OwnerConnectionString))
        {
            await holder.OpenAsync(Token);
            await using var transaction = await holder.BeginTransactionAsync(Token);
            await using var hold = new NpgsqlCommand("SELECT 1 FROM ledger.account_balances WHERE account_id = $1 FOR UPDATE", holder, transaction);
            hold.Parameters.AddWithValue(a);
            await hold.ExecuteNonQueryAsync(Token);

            await Assert.ThrowsAsync<LedgerUnavailableException>(() => ledger.TransferAsync(a, b, 40, key));
        }

        var retry = await ledger.TransferAsync(a, b, 40, key);
        Assert.Equal((201, false), (retry.StatusCode, retry.Replayed));
        Assert.Equal(60, await ledger.BalanceAsync(a));
    }

    /// <summary>Waits on what PostgreSQL reports, not on a clock.</summary>
    private static async Task WaitForBlockedSessionAsync(LedgerHarness ledger)
    {
        while (await ledger.CountAsync("""
            SELECT count(*) FROM pg_stat_activity WHERE cardinality(pg_blocking_pids(pid)) > 0 AND query LIKE '%idempotency_records%'
            """) == 0)
        {
            await Task.Delay(10, Token);
        }
    }
}
