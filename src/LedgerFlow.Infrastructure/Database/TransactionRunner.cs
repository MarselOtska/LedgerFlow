using LedgerFlow.Application;
using Microsoft.Extensions.Logging;
using Npgsql;
using Polly;
using Polly.Retry;

namespace LedgerFlow.Infrastructure.Database;

/// <summary>
/// Runs a unit of work in one transaction and starts it again after failures that a second attempt can fix.
/// Retrying is safe even when the connection dies during COMMIT and the outcome is unknown: the next attempt claims the
/// same idempotency key, and finds the committed result if there is one.
/// </summary>
public sealed partial class TransactionRunner : ITransactionRunner
{
    public const int MaxAttempts = 4;

    private readonly ILedgerSessionFactory _sessions;
    private readonly ResiliencePipeline _pipeline;

    public TransactionRunner(ILedgerSessionFactory sessions, LedgerMetrics metrics, ILogger<TransactionRunner> logger)
    {
        _sessions = sessions;
        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>(e => RetryCause(e) is not null),
                MaxRetryAttempts = MaxAttempts - 1,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(20),
                MaxDelay = TimeSpan.FromMilliseconds(500),
                OnRetry = args =>
                {
                    var cause = RetryCause((NpgsqlException)args.Outcome.Exception!)!;
                    metrics.TransactionRetried(cause);
                    LogRetry(logger, args.AttemptNumber + 1, cause);
                    return default;
                },
            })
            .Build();
    }

    public async Task<T> RunAsync<T>(Func<ILedgerSession, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await _pipeline.ExecuteAsync(async token =>
            {
                await using var session = await _sessions.BeginAsync(token);
                var result = await work(session, token);
                await session.CommitAsync(token);
                return result;
            }, cancellationToken);
        }
        catch (NpgsqlException e) when (IsUnavailable(e))
        {
            throw new LedgerUnavailableException("The ledger could not complete the transaction in time. Retry with the same key.", e);
        }
    }

    internal static string? RetryCause(NpgsqlException exception) => exception switch
    {
        PostgresException { SqlState: PostgresErrorCodes.SerializationFailure } => "serialization_failure",
        PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } => "deadlock",
        PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled } => null,

        // A timeout already cost the caller seconds. Waiting for it again would only add load to a slow database.
        { InnerException: TimeoutException } => null,
        { IsTransient: true } => "connection",
        _ => null,
    };

    private static bool IsUnavailable(NpgsqlException exception) =>
        RetryCause(exception) is not null
        || exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled }
        || exception.InnerException is TimeoutException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transaction attempt {Attempt} failed ({Cause}), retrying")]
    private static partial void LogRetry(ILogger logger, int attempt, string cause);
}
