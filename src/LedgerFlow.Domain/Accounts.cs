namespace LedgerFlow.Domain;

public enum EntryDirection
{
    Debit,
    Credit,
}

public enum AccountKind
{
    /// <summary>Money owed to a customer: a liability of the operator, so credit-normal.</summary>
    Customer,

    /// <summary>The cash the simulator starts from: an asset of the operator, so debit-normal.</summary>
    SystemFunding,
}

public enum AccountStatus
{
    Active,
    Frozen,
}

public static class AccountKindRules
{
    extension(AccountKind kind)
    {
        /// <summary>The side on which a posting increases the displayed balance.</summary>
        public EntryDirection NormalSide => kind switch
        {
            AccountKind.Customer => EntryDirection.Credit,
            AccountKind.SystemFunding => EntryDirection.Debit,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        /// <summary>Customer accounts can never be overdrawn. The funding account is the origin of simulated money.</summary>
        public bool AllowsNegativeBalance => kind is AccountKind.SystemFunding;
    }
}

/// <summary>An account as read while its balance row is locked by the current transaction.</summary>
public sealed record AccountSnapshot(
    Guid Id,
    string TenantId,
    AccountKind Kind,
    AccountStatus Status,
    Currency Currency,
    long PostedDebits,
    long PostedCredits,
    long Version)
{
    public Money Balance => new(
        Kind.NormalSide == EntryDirection.Credit
            ? checked(PostedCredits - PostedDebits)
            : checked(PostedDebits - PostedCredits),
        Currency);
}
