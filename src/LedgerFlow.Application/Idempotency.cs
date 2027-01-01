using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LedgerFlow.Contracts;

namespace LedgerFlow.Application;

public static class RequestFingerprint
{
    /// <summary>
    /// SHA-256 over the parsed command, not the raw body, so whitespace and property order in the client's JSON
    /// do not matter. Property order here is the declaration order of the canonical record.
    /// </summary>
    public static string Compute<T>(string operation, T canonicalRequest)
    {
        var json = JsonSerializer.Serialize(canonicalRequest, LedgerJson.Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"v1\n{operation}\n{json}")));
    }
}

public static class IdempotencyKeys
{
    public const int MaxLength = 128;

    public static bool IsValid(string? key) =>
        key is { Length: > 0 and <= MaxLength } && key.All(c => c is > ' ' and <= '~');
}

/// <summary>
/// Gives a command one committed effect per key. The claim, the business writes and the stored response share a
/// transaction, so there is no state in which a key is taken but its result is missing.
/// </summary>
public sealed class IdempotentExecutor(ITransactionRunner transactions, LedgerMetrics metrics)
{
    public async Task<CommandResult> ExecuteAsync<TRequest>(
        CommandContext context,
        string operation,
        TRequest canonicalRequest,
        Func<ILedgerSession, CancellationToken, Task<StoredResponse>> work,
        CancellationToken cancellationToken)
    {
        if (!IdempotencyKeys.IsValid(context.IdempotencyKey))
        {
            throw new RequestRefusedException(Problems.Invalid("Idempotency-Key",
                $"Send an Idempotency-Key header of 1 to {IdempotencyKeys.MaxLength} printable ASCII characters without spaces."));
        }

        var scope = new IdempotencyScope(context.Caller.TenantId, operation, context.IdempotencyKey);
        var fingerprint = RequestFingerprint.Compute(operation, canonicalRequest);

        var result = await transactions.RunAsync(async (session, token) =>
        {
            if (await session.ClaimIdempotencyKeyAsync(scope, fingerprint, token) is { } existing)
            {
                return existing.Fingerprint == fingerprint
                    ? new CommandResult(existing.Response.StatusCode, existing.Response.Body, existing.Response.ResourceId, Replayed: true)
                    : throw new RequestRefusedException(Problems.KeyReused());
            }

            var response = await work(session, token);
            session.CompleteIdempotencyKey(scope, response);
            return new CommandResult(response.StatusCode, response.Body, response.ResourceId, Replayed: false);
        }, cancellationToken);

        if (result.Replayed)
        {
            metrics.IdempotentReplay(operation);
        }

        return result;
    }
}
