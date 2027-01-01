using LedgerFlow.Domain;

namespace LedgerFlow.Application;

/// <summary>The spelling of domain values in the database and the API. Changing one is a breaking change.</summary>
public static class Names
{
    public static string Of(EntryDirection value) => value == EntryDirection.Debit ? "debit" : "credit";

    public static string Of(AccountKind value) => value == AccountKind.Customer ? "customer" : "system_funding";

    public static string Of(AccountStatus value) => value == AccountStatus.Active ? "active" : "frozen";

    public static string Of(TransferKind value) => value == TransferKind.Transfer ? "transfer" : "reversal";

    public static string Of(TransferStatus value) => value == TransferStatus.Posted ? "posted" : "rejected";

    public static string Of(JournalKind value) => value switch
    {
        JournalKind.Opening => "opening",
        JournalKind.Transfer => "transfer",
        JournalKind.Reversal => "reversal",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static AccountKind ParseAccountKind(string value) => value switch
    {
        "customer" => AccountKind.Customer,
        "system_funding" => AccountKind.SystemFunding,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static AccountStatus ParseAccountStatus(string value) => value switch
    {
        "active" => AccountStatus.Active,
        "frozen" => AccountStatus.Frozen,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static TransferKind ParseTransferKind(string value) => value switch
    {
        "transfer" => TransferKind.Transfer,
        "reversal" => TransferKind.Reversal,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static TransferStatus ParseTransferStatus(string value) => value switch
    {
        "posted" => TransferStatus.Posted,
        "rejected" => TransferStatus.Rejected,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };
}
