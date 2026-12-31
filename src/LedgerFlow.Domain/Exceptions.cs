namespace LedgerFlow.Domain;

public sealed class UnbalancedJournalException(string message) : InvalidOperationException(message);

public sealed class CurrencyMismatchException(Currency left, Currency right)
    : InvalidOperationException($"Cannot combine {left} with {right}.");
