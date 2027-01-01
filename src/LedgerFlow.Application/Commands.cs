using LedgerFlow.Contracts;

namespace LedgerFlow.Application;

/// <summary>The authenticated client. Every read and write is scoped to its tenant.</summary>
public sealed record Caller(string Name, string TenantId, bool IsOperator);

public sealed record CommandContext(Caller Caller, string IdempotencyKey, string? TraceId, string? TraceParent);

/// <summary>The exact response a client receives. The same bytes are stored and replayed for a repeated key.</summary>
public sealed record CommandResult(int StatusCode, string Body, Guid? ResourceId, bool Replayed)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>
/// A refusal that is not recorded: the transaction rolls back and the idempotency key stays free.
/// Used when the request could succeed later without changing, or never reached the ledger.
/// </summary>
public sealed class RequestRefusedException(Problem problem) : Exception(problem.Detail)
{
    public Problem Problem { get; } = problem;
}

/// <summary>The database could not finish the work within the retry budget. Safe to retry with the same key.</summary>
public sealed class LedgerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class Problems
{
    public static Problem Validation(IReadOnlyDictionary<string, string> errors) =>
        Problem.Create("validation_failed", "The request is not valid", 400, "One or more fields are not valid.", errors);

    public static Problem Invalid(string field, string message) =>
        Validation(new Dictionary<string, string>(StringComparer.Ordinal) { [field] = message });

    public static Problem NotFound(string what) =>
        Problem.Create("not_found", $"{what} not found", 404, $"No such {what.ToLowerInvariant()} exists for this client.");

    public static Problem KeyReused() =>
        Problem.Create("idempotency_key_reused", "Idempotency key already used", 409,
            "This Idempotency-Key was already used for a different request. Use a new key for a new operation.");
}
