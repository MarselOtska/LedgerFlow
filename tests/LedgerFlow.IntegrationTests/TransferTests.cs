using System.Text.Json;
using LedgerFlow.Application;
using LedgerFlow.Contracts;
using LedgerFlow.Domain;
using LedgerFlow.Tests;

namespace LedgerFlow.IntegrationTests;

public class TransferTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Moving_250_of_1000_leaves_750_and_750_and_the_total_unchanged()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100_000), await ledger.OpenAccountAsync(50_000));

        var result = await ledger.TransferAsync(a, b, 25_000);

        Assert.Equal(201, result.StatusCode);
        Assert.Equal(75_000, await ledger.BalanceAsync(a));
        Assert.Equal(75_000, await ledger.BalanceAsync(b));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task A_transfer_commits_with_its_event_audit_entry_and_stored_response()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();

        var result = await ledger.TransferAsync(a, b, 40, key);

        var transfer = JsonSerializer.Deserialize<TransferResponse>(result.Body, LedgerJson.Options)!;
        Assert.Equal(1, await ledger.CountAsync("SELECT count(*) FROM ledger.journal_entries WHERE id = $1 AND transfer_id = $2", transfer.JournalId!.Value, transfer.Id));
        Assert.Equal(1, await ledger.RowsAsync("outbox_messages", "type = 'transfer.posted' AND dispatched_at IS NULL"));
        Assert.Equal(1, await ledger.RowsAsync("audit_events", $"entity_id = '{transfer.Id}'"));
        Assert.Equal(1, await ledger.RowsAsync("idempotency_records", $"key = '{key}' AND status_code = 201 AND completed_at IS NOT NULL"));
    }

    [Fact]
    public async Task Opening_balances_come_from_the_funding_account_through_a_balanced_journal()
    {
        await using var ledger = new LedgerHarness(postgres);
        await ledger.OpenAccountAsync(100_000);
        await ledger.OpenAccountAsync(50_000);

        var funded = await ledger.CountAsync("""
            SELECT b.posted_debits - b.posted_credits FROM ledger.accounts a JOIN ledger.account_balances b ON b.account_id = a.id
            WHERE a.tenant_id = $1 AND a.kind = 'system_funding'
            """, ledger.Tenant);

        Assert.Equal(150_000, funded);
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task The_same_key_and_request_return_the_original_response()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();

        var first = await ledger.TransferAsync(a, b, 40, key);
        var second = await ledger.TransferAsync(a, b, 40, key);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal((first.StatusCode, first.Body, first.ResourceId), (second.StatusCode, second.Body, second.ResourceId));
        Assert.Equal(60, await ledger.BalanceAsync(a));
        Assert.Equal(1, await ledger.RowsAsync("transfers"));
    }

    [Fact]
    public async Task The_same_key_with_another_request_is_a_conflict_and_changes_nothing()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();
        await ledger.TransferAsync(a, b, 40, key);

        var refused = await Assert.ThrowsAsync<RequestRefusedException>(() => ledger.TransferAsync(a, b, 41, key));

        Assert.Equal(409, refused.Problem.Status);
        Assert.Equal(60, await ledger.BalanceAsync(a));
    }

    [Fact]
    public async Task Two_tenants_may_use_the_same_key()
    {
        await using var one = new LedgerHarness(postgres);
        await using var two = new LedgerHarness(postgres);
        var key = LedgerHarness.NewKey();
        var first = await one.TransferAsync(await one.OpenAccountAsync(100), await one.OpenAccountAsync(0), 40, key);
        var second = await two.TransferAsync(await two.OpenAccountAsync(100), await two.OpenAccountAsync(0), 40, key);

        Assert.False(second.Replayed);
        Assert.NotEqual(first.ResourceId, second.ResourceId);
    }

    [Fact]
    public async Task A_rejection_is_stored_and_replayed_even_after_the_account_is_funded()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(10), await ledger.OpenAccountAsync(1_000));
        var key = LedgerHarness.NewKey();
        var first = await ledger.TransferAsync(a, b, 40, key);
        await ledger.TransferAsync(b, a, 500);

        var second = await ledger.TransferAsync(a, b, 40, key);

        Assert.Equal((422, TransferRules.InsufficientFunds), (first.StatusCode, LedgerHarness.CodeOf(first)));
        Assert.True(second.Replayed);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(510, await ledger.BalanceAsync(a));
        Assert.Equal(1, await ledger.RowsAsync("transfers", "status = 'rejected'"));
        Assert.Equal(1, await ledger.RowsAsync("outbox_messages", "type = 'transfer.rejected'"));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task Another_tenants_account_looks_like_a_missing_one()
    {
        await using var ledger = new LedgerHarness(postgres);
        await using var other = new LedgerHarness(postgres);
        var (own, foreign) = (await ledger.OpenAccountAsync(100), await other.OpenAccountAsync(100));

        var toForeign = await Assert.ThrowsAsync<RequestRefusedException>(() => ledger.TransferAsync(own, foreign, 10));
        var fromForeign = await Assert.ThrowsAsync<RequestRefusedException>(() => ledger.TransferAsync(foreign, own, 10));
        var missing = await Assert.ThrowsAsync<RequestRefusedException>(() => ledger.TransferAsync(own, Guid.NewGuid(), 10));

        Assert.All([toForeign, fromForeign, missing], e => Assert.Equal(missing.Problem, e.Problem));
        Assert.Equal(404, missing.Problem.Status);
        Assert.Equal(100, await other.BalanceAsync(foreign));
    }

    [Fact]
    public async Task A_refused_request_does_not_burn_its_key()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var key = LedgerHarness.NewKey();
        await Assert.ThrowsAsync<RequestRefusedException>(() => ledger.TransferAsync(a, Guid.NewGuid(), 10, key));

        var corrected = await ledger.TransferAsync(a, b, 10, key);

        Assert.Equal((201, false), (corrected.StatusCode, corrected.Replayed));
    }

    [Fact]
    public async Task The_funding_account_cannot_be_used_to_create_money()
    {
        await using var ledger = new LedgerHarness(postgres);
        var account = await ledger.OpenAccountAsync(100);
        await using var command = ledger.Service.CreateCommand("SELECT id FROM ledger.accounts WHERE tenant_id = $1 AND kind = 'system_funding'");
        command.Parameters.AddWithValue(ledger.Tenant);
        var funding = (Guid)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;

        var result = await ledger.TransferAsync(funding, account, 1_000);

        Assert.Equal(TransferRules.SystemAccount, LedgerHarness.CodeOf(result));
        Assert.Equal(100, await ledger.BalanceAsync(account));
    }

    [Fact]
    public async Task Currencies_are_not_converted()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (eur, jpy) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(100, "JPY"));

        Assert.Equal(TransferRules.CurrencyMismatch, LedgerHarness.CodeOf(await ledger.TransferAsync(eur, jpy, 10)));
    }

    [Fact]
    public async Task A_reversal_moves_the_money_back_once()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0));
        var original = (await ledger.TransferAsync(a, b, 40)).ResourceId!.Value;
        var key = LedgerHarness.NewKey();

        var reversal = await ledger.ReverseAsync(original, key);
        var retry = await ledger.ReverseAsync(original, key);
        var second = await ledger.ReverseAsync(original);
        var ofReversal = await ledger.ReverseAsync(reversal.ResourceId!.Value);

        Assert.Equal(201, reversal.StatusCode);
        Assert.Equal((true, reversal.Body), (retry.Replayed, retry.Body));
        Assert.Equal(TransferRules.AlreadyReversed, LedgerHarness.CodeOf(second));
        Assert.Equal(TransferRules.NotReversible, LedgerHarness.CodeOf(ofReversal));
        Assert.Equal((100L, 0L), (await ledger.BalanceAsync(a), await ledger.BalanceAsync(b)));
        await ledger.AssertLedgerIsSoundAsync();
    }

    [Fact]
    public async Task A_reversal_the_payee_can_no_longer_afford_is_rejected_and_can_be_tried_again()
    {
        await using var ledger = new LedgerHarness(postgres);
        var (a, b, c) = (await ledger.OpenAccountAsync(100), await ledger.OpenAccountAsync(0), await ledger.OpenAccountAsync(0));
        var original = (await ledger.TransferAsync(a, b, 40)).ResourceId!.Value;
        await ledger.TransferAsync(b, c, 40);

        var rejected = await ledger.ReverseAsync(original);
        await ledger.TransferAsync(c, b, 40);
        var accepted = await ledger.ReverseAsync(original);

        Assert.Equal(TransferRules.InsufficientFunds, LedgerHarness.CodeOf(rejected));
        Assert.Equal(201, accepted.StatusCode);
        Assert.Equal(100, await ledger.BalanceAsync(a));
    }
}
