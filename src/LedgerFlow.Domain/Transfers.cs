namespace LedgerFlow.Domain;

public enum TransferKind
{
    Transfer,
    Reversal,
}

public enum TransferStatus
{
    /// <summary>Committed together with a balanced journal.</summary>
    Posted,

    /// <summary>Refused by a business rule. Recorded for audit and replay; moved no money.</summary>
    Rejected,
}

/// <summary>A business refusal: deterministic, safe to store, and replayed for the same idempotency key.</summary>
public sealed record Rejection(string Code, string Message);

/// <summary>A transfer never changes after commit. A correction is a new transfer that points at the original.</summary>
public sealed record Transfer(
    Guid Id,
    string TenantId,
    TransferKind Kind,
    TransferStatus Status,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    Money Amount,
    string Reference,
    Rejection? Rejection,
    Guid? ReversesTransferId);

public static class TransferRules
{
    /// <summary>
    /// Upper bound for one transfer: 10^13 minor units (100 billion EUR). Keeps every amount well inside
    /// the range a JSON client can represent exactly (2^53) and leaves headroom in the 64-bit totals.
    /// </summary>
    public const long MaxAmountMinor = 10_000_000_000_000;

    public const string InsufficientFunds = "insufficient_funds";
    public const string AccountFrozen = "account_frozen";
    public const string SystemAccount = "system_account";
    public const string CurrencyMismatch = "currency_mismatch";
    public const string BalanceLimitExceeded = "balance_limit_exceeded";
    public const string AlreadyReversed = "transfer_already_reversed";
    public const string NotReversible = "transfer_not_reversible";

    /// <summary>Checks that need no database state. Returns a message per invalid field.</summary>
    public static IReadOnlyDictionary<string, string> Validate(Guid source, Guid destination, long amountMinor, Currency? currency)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source == Guid.Empty)
        {
            errors["sourceAccountId"] = "A source account is required.";
        }

        if (destination == Guid.Empty)
        {
            errors["destinationAccountId"] = "A destination account is required.";
        }
        else if (source == destination)
        {
            errors["destinationAccountId"] = "Source and destination must be different accounts.";
        }

        if (amountMinor <= 0)
        {
            errors["amountMinor"] = "The amount must be greater than zero.";
        }
        else if (amountMinor > MaxAmountMinor)
        {
            errors["amountMinor"] = $"The amount must not exceed {MaxAmountMinor} minor units.";
        }

        if (currency is null)
        {
            errors["currency"] = "The currency is not supported by this ledger.";
        }

        return errors;
    }

    /// <summary>Decides on locked state. Calling this before the balance rows are locked would race.</summary>
    public static Rejection? Evaluate(AccountSnapshot source, AccountSnapshot destination, Money amount)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        if (source.Kind != AccountKind.Customer || destination.Kind != AccountKind.Customer)
        {
            // Without this, a transfer out of the funding account would create money.
            return new Rejection(SystemAccount, "System accounts take part in opening balances only.");
        }

        if (source.Status != AccountStatus.Active || destination.Status != AccountStatus.Active)
        {
            return new Rejection(AccountFrozen, "One of the accounts is frozen.");
        }

        if (source.Currency != amount.Currency || destination.Currency != amount.Currency)
        {
            return new Rejection(CurrencyMismatch, "Both accounts must hold the transfer currency. LedgerFlow does not convert.");
        }

        if (source.Balance < amount)
        {
            return new Rejection(InsufficientFunds, "The source account does not have enough available funds.");
        }

        // The source cannot overflow: its new debit total is at most its credit total.
        return long.MaxValue - amount.MinorUnits < destination.PostedCredits
            ? new Rejection(BalanceLimitExceeded, "The transfer would exceed the largest balance the ledger can represent.")
            : null;
    }

    public static Rejection? EvaluateReversal(Transfer original, bool alreadyReversed)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Status != TransferStatus.Posted || original.Kind != TransferKind.Transfer)
        {
            return new Rejection(NotReversible, "Only a posted transfer can be reversed, and a reversal cannot itself be reversed.");
        }

        return alreadyReversed
            ? new Rejection(AlreadyReversed, "This transfer has already been reversed.")
            : null;
    }
}
