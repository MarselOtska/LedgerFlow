using FsCheck;
using FsCheck.Xunit;
using LedgerFlow.Domain;

namespace LedgerFlow.UnitTests;

public class TransferRulesTests
{
    private static readonly Currency Usd = new("USD", 2);

    private static AccountSnapshot Account(
        long credits, long debits = 0, AccountKind kind = AccountKind.Customer, AccountStatus status = AccountStatus.Active, Currency? currency = null) =>
        new(Guid.NewGuid(), "tenant", kind, status, currency ?? Currency.Eur, debits, credits, 1);

    private static Money Eur(long minor) => new(minor, Currency.Eur);

    private static string? Decide(AccountSnapshot source, AccountSnapshot destination, long minor) =>
        TransferRules.Evaluate(source, destination, Eur(minor))?.Code;

    [Fact]
    public void A_transfer_of_the_whole_balance_is_accepted() => Assert.Null(Decide(Account(100), Account(0), 100));

    [Fact]
    public void One_minor_unit_more_than_the_balance_is_rejected() =>
        Assert.Equal(TransferRules.InsufficientFunds, Decide(Account(100), Account(0), 101));

    [Fact]
    public void Funding_accounts_cannot_send_or_receive_transfers()
    {
        var funding = Account(0, 1_000, AccountKind.SystemFunding);

        Assert.Equal(TransferRules.SystemAccount, Decide(funding, Account(0), 1));
        Assert.Equal(TransferRules.SystemAccount, Decide(Account(100), funding, 1));
    }

    [Fact]
    public void A_frozen_account_blocks_the_transfer_on_either_side()
    {
        var frozen = Account(100, status: AccountStatus.Frozen);

        Assert.Equal(TransferRules.AccountFrozen, Decide(frozen, Account(0), 1));
        Assert.Equal(TransferRules.AccountFrozen, Decide(Account(100), frozen, 1));
    }

    [Fact]
    public void Currencies_are_never_converted()
    {
        Assert.Equal(TransferRules.CurrencyMismatch, Decide(Account(100, currency: Usd), Account(0), 1));
        Assert.Equal(TransferRules.CurrencyMismatch, Decide(Account(100), Account(0, currency: Usd), 1));
    }

    [Fact]
    public void A_total_that_would_overflow_is_a_rejection_and_not_an_exception()
    {
        Assert.Equal(TransferRules.BalanceLimitExceeded, Decide(Account(100), Account(long.MaxValue), 1));
        Assert.Null(Decide(Account(long.MaxValue, long.MaxValue - 50), Account(long.MaxValue - 50), 50));
    }

    [Property]
    public bool An_accepted_transfer_never_overdraws(NonNegativeInt balance, PositiveInt amount) =>
        (Decide(Account(balance.Get), Account(0), amount.Get) is null) == (amount.Get <= balance.Get);

    [Fact]
    public void Validation_reports_every_invalid_field()
    {
        var errors = TransferRules.Validate(Guid.Empty, Guid.Empty, 0, null);

        Assert.Equal(["amountMinor", "currency", "destinationAccountId", "sourceAccountId"], errors.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(TransferRules.MaxAmountMinor, true)]
    [InlineData(TransferRules.MaxAmountMinor + 1, false)]
    public void Amounts_must_be_positive_and_bounded(long minor, bool valid) =>
        Assert.Equal(valid, TransferRules.Validate(Guid.NewGuid(), Guid.NewGuid(), minor, Currency.Eur).Count == 0);

    [Fact]
    public void An_account_cannot_pay_itself()
    {
        var account = Guid.NewGuid();

        Assert.Contains("destinationAccountId", TransferRules.Validate(account, account, 1, Currency.Eur).Keys);
    }

    [Theory]
    [InlineData(TransferKind.Transfer, TransferStatus.Posted, false, null)]
    [InlineData(TransferKind.Transfer, TransferStatus.Posted, true, TransferRules.AlreadyReversed)]
    [InlineData(TransferKind.Transfer, TransferStatus.Rejected, false, TransferRules.NotReversible)]
    [InlineData(TransferKind.Reversal, TransferStatus.Posted, false, TransferRules.NotReversible)]
    public void Only_a_posted_transfer_can_be_reversed_and_only_once(TransferKind kind, TransferStatus status, bool reversed, string? expected)
    {
        var transfer = new Transfer(Guid.NewGuid(), "tenant", kind, status, Guid.NewGuid(), Guid.NewGuid(), Eur(10), "", null, null);

        Assert.Equal(expected, TransferRules.EvaluateReversal(transfer, reversed)?.Code);
    }
}
