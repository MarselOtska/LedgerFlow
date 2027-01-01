using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LedgerFlow.Domain;

namespace LedgerFlow.UnitTests;

public class JournalTests
{
    private static Posting Line(EntryDirection direction, long minor, Currency? currency = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), direction, new Money(minor, currency ?? Currency.Eur));

    private static JournalEntry Create(params Posting[] postings) => JournalEntry.Create(JournalKind.Transfer, "test", postings);

    [Fact]
    public void One_debit_may_be_split_over_several_credits()
    {
        var journal = Create(Line(EntryDirection.Debit, 100), Line(EntryDirection.Credit, 60), Line(EntryDirection.Credit, 40));

        Assert.Equal(3, journal.Postings.Count);
    }

    [Fact]
    public void Debits_that_differ_from_credits_are_rejected() =>
        Assert.Throws<UnbalancedJournalException>(() => Create(Line(EntryDirection.Debit, 100), Line(EntryDirection.Credit, 99)));

    [Fact]
    public void Each_currency_must_balance_on_its_own() =>
        Assert.Throws<UnbalancedJournalException>(() =>
            Create(Line(EntryDirection.Debit, 100), Line(EntryDirection.Credit, 100, new Currency("USD", 2))));

    [Fact]
    public void A_single_posting_is_rejected() =>
        Assert.Throws<UnbalancedJournalException>(() => Create(Line(EntryDirection.Debit, 100)));

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void Amounts_that_are_not_positive_are_rejected(long minor) =>
        Assert.Throws<UnbalancedJournalException>(() => Create(Line(EntryDirection.Debit, minor), Line(EntryDirection.Credit, minor)));

    [Fact]
    public void Totals_that_overflow_throw_instead_of_appearing_balanced() =>
        Assert.Throws<OverflowException>(() => Create(
            Line(EntryDirection.Debit, long.MaxValue), Line(EntryDirection.Debit, long.MaxValue), Line(EntryDirection.Credit, 1)));

    [Fact]
    public void Changing_the_callers_list_afterwards_does_not_change_the_journal()
    {
        var lines = new List<Posting> { Line(EntryDirection.Debit, 100), Line(EntryDirection.Credit, 100) };
        var journal = JournalEntry.Create(JournalKind.Transfer, "test", lines);

        lines.RemoveAt(0);

        Assert.Equal(2, journal.Postings.Count);
    }

    [Property]
    public bool A_movement_debits_and_credits_the_same_amount(PositiveInt minor)
    {
        var (payer, payee) = (Guid.NewGuid(), Guid.NewGuid());
        var amount = new Money(minor.Get, Currency.Eur);

        var journal = JournalEntry.Movement(JournalKind.Transfer, "test", payer, payee, amount);

        return journal.Postings.Single(p => p.Direction == EntryDirection.Debit) is var debit && debit.AccountId == payer && debit.Amount == amount
            && journal.Postings.Single(p => p.Direction == EntryDirection.Credit) is var credit && credit.AccountId == payee && credit.Amount == amount;
    }

    /// <summary>Create accepts a set of postings exactly when debits equal credits.</summary>
    [Property(MaxTest = 500)]
    public bool Create_accepts_exactly_the_balanced_sets(NonEmptyArray<PositiveInt> debits, NonEmptyArray<PositiveInt> credits, bool forceBalance)
    {
        var lines = debits.Get.Select(d => Line(EntryDirection.Debit, d.Get))
            .Concat(credits.Get.Select(c => Line(EntryDirection.Credit, c.Get))).ToList();
        var difference = debits.Get.Sum(d => (long)d.Get) - credits.Get.Sum(c => (long)c.Get);
        if (forceBalance && difference != 0)
        {
            lines.Add(Line(difference > 0 ? EntryDirection.Credit : EntryDirection.Debit, Math.Abs(difference)));
            difference = 0;
        }

        try
        {
            Create([.. lines]);
            return difference == 0;
        }
        catch (UnbalancedJournalException)
        {
            return difference != 0;
        }
    }
}
