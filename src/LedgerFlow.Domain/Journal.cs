namespace LedgerFlow.Domain;

public enum JournalKind
{
    Opening,
    Transfer,
    Reversal,
}

/// <summary>One side of a journal entry. The amount is always positive; the direction carries the sign.</summary>
public sealed record Posting(Guid Id, Guid AccountId, EntryDirection Direction, Money Amount);

/// <summary>
/// A balanced set of postings. The only way to obtain one is <see cref="Create"/>, so an unbalanced
/// journal cannot be represented in application code. PostgreSQL checks the same rule again at commit.
/// </summary>
public sealed class JournalEntry
{
    private JournalEntry(Guid id, JournalKind kind, string description, IReadOnlyList<Posting> postings)
    {
        Id = id;
        Kind = kind;
        Description = description;
        Postings = postings;
    }

    public Guid Id { get; }

    public JournalKind Kind { get; }

    public string Description { get; }

    public IReadOnlyList<Posting> Postings { get; }

    public static JournalEntry Create(JournalKind kind, string description, IReadOnlyList<Posting> postings)
    {
        ArgumentNullException.ThrowIfNull(postings);
        if (postings.Count < 2)
        {
            throw new UnbalancedJournalException("A journal entry needs at least two postings.");
        }

        if (postings.FirstOrDefault(p => !p.Amount.IsPositive) is { } invalid)
        {
            throw new UnbalancedJournalException($"Posting amounts must be positive, got {invalid.Amount}.");
        }

        foreach (var perCurrency in postings.GroupBy(p => p.Amount.Currency))
        {
            var debits = Total(perCurrency, EntryDirection.Debit);
            var credits = Total(perCurrency, EntryDirection.Credit);
            if (debits != credits)
            {
                throw new UnbalancedJournalException(
                    $"Debits ({new Money(debits, perCurrency.Key)}) do not equal credits ({new Money(credits, perCurrency.Key)}).");
            }
        }

        return new JournalEntry(Guid.CreateVersion7(), kind, description, [.. postings]);
    }

    /// <summary>
    /// Moves money between two accounts of the same normal side: the payer is debited and the payee credited.
    /// Also used for opening balances, where the funding account is debited and the customer credited.
    /// </summary>
    public static JournalEntry Movement(JournalKind kind, string description, Guid debitAccount, Guid creditAccount, Money amount) =>
        Create(kind, description,
        [
            new Posting(Guid.CreateVersion7(), debitAccount, EntryDirection.Debit, amount),
            new Posting(Guid.CreateVersion7(), creditAccount, EntryDirection.Credit, amount),
        ]);

    private static long Total(IEnumerable<Posting> postings, EntryDirection direction) =>
        postings.Where(p => p.Direction == direction).Aggregate(0L, (sum, p) => checked(sum + p.Amount.MinorUnits));
}
