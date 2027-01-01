using System.Diagnostics;
using System.Text.Json;
using LedgerFlow.Contracts;
using LedgerFlow.Domain;

namespace LedgerFlow.Application;

public sealed class TransferHandler(IdempotentExecutor executor, CurrencyCatalog currencies, LedgerMetrics metrics, TimeProvider time)
{
    public const string CreateOperation = "transfer.create";
    public const string ReverseOperation = "transfer.reverse";
    public const int MaxReferenceLength = 140;

    public async Task<CommandResult> CreateAsync(CommandContext context, CreateTransferRequest request, CancellationToken cancellationToken)
    {
        var currency = currencies.Find(request.Currency);
        var reference = request.Reference?.Trim() ?? "";
        var errors = new Dictionary<string, string>(
            TransferRules.Validate(request.SourceAccountId, request.DestinationAccountId, request.AmountMinor, currency), StringComparer.Ordinal);
        AddReferenceError(errors, "reference", reference);
        if (currency is null || errors.Count > 0)
        {
            throw new RequestRefusedException(Problems.Validation(errors));
        }

        var amount = new Money(request.AmountMinor, currency);
        var canonical = new
        {
            sourceAccountId = request.SourceAccountId,
            destinationAccountId = request.DestinationAccountId,
            amountMinor = request.AmountMinor,
            currency = currency.Code,
            reference,
        };

        return await MeasureAsync(context, CreateOperation, canonical, async (session, token) =>
        {
            var accounts = await session.LockAccountsAsync(context.Caller.TenantId, [request.SourceAccountId, request.DestinationAccountId], token);
            if (!accounts.TryGetValue(request.SourceAccountId, out var source) || !accounts.TryGetValue(request.DestinationAccountId, out var destination))
            {
                throw new RequestRefusedException(Problems.NotFound("Account"));
            }

            return Decide(session, context, TransferKind.Transfer, source, destination, amount, reference, reverses: null,
                TransferRules.Evaluate(source, destination, amount));
        }, cancellationToken);
    }

    public async Task<CommandResult> ReverseAsync(CommandContext context, Guid transferId, ReverseTransferRequest request, CancellationToken cancellationToken)
    {
        var reason = request.Reason?.Trim() ?? "";
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        AddReferenceError(errors, "reason", reason);
        if (errors.Count > 0)
        {
            throw new RequestRefusedException(Problems.Validation(errors));
        }

        return await MeasureAsync(context, ReverseOperation, new { transferId, reason }, async (session, token) =>
        {
            var original = await session.FindTransferAsync(context.Caller.TenantId, transferId, token)
                ?? throw new RequestRefusedException(Problems.NotFound("Transfer"));

            // The money flows back, so source and destination swap. Competing reversals of one transfer lock the
            // same two rows, which is what makes the "already reversed" check below race-free.
            var accounts = await session.LockAccountsAsync(context.Caller.TenantId, [original.SourceAccountId, original.DestinationAccountId], token);
            var source = accounts[original.DestinationAccountId];
            var destination = accounts[original.SourceAccountId];
            var rejection = TransferRules.EvaluateReversal(original, await session.IsReversedAsync(transferId, token))
                ?? TransferRules.Evaluate(source, destination, original.Amount);

            return Decide(session, context, TransferKind.Reversal, source, destination, original.Amount,
                reason.Length > 0 ? reason : $"Reversal of {original.Id}", original.Id, rejection);
        }, cancellationToken);
    }

    private StoredResponse Decide(
        ILedgerSession session, CommandContext context, TransferKind kind, AccountSnapshot source, AccountSnapshot destination,
        Money amount, string reference, Guid? reverses, Rejection? rejection)
    {
        var tenant = context.Caller.TenantId;
        var now = time.Now();
        var status = rejection is null ? TransferStatus.Posted : TransferStatus.Rejected;
        var transfer = new Transfer(Guid.CreateVersion7(now), tenant, kind, status, source.Id, destination.Id, amount, reference, rejection, reverses);
        session.RecordTransfer(transfer, context, now);
        session.AppendAudit(new AuditEntry(tenant, context.Caller.Name, $"{Names.Of(kind)}.{Names.Of(status)}", "transfer", transfer.Id, context.TraceId, now));

        if (rejection is not null)
        {
            session.Enqueue(Events.Create(EventTypes.TransferRejected, context, transfer.Id, now,
                new TransferRejectedV1(transfer.Id, rejection.Code, amount.MinorUnits, amount.Currency.Code)), context.TraceParent);
            var problem = Problem.Create(rejection.Code, "Transfer rejected", 422, rejection.Message) with { TransferId = transfer.Id, TraceId = context.TraceId };
            return new StoredResponse(422, JsonSerializer.Serialize(problem, LedgerJson.Options), transfer.Id);
        }

        var journal = JournalEntry.Movement(
            kind == TransferKind.Transfer ? JournalKind.Transfer : JournalKind.Reversal,
            reference.Length > 0 ? reference : "Transfer", source.Id, destination.Id, amount);
        session.PostJournal(journal, tenant, transfer.Id, now);
        session.Enqueue(reverses is { } original
            ? Events.Create(EventTypes.TransferReversed, context, transfer.Id, now,
                new TransferReversedV1(transfer.Id, original, journal.Id, source.Id, destination.Id, amount.MinorUnits, amount.Currency.Code))
            : Events.Create(EventTypes.TransferPosted, context, transfer.Id, now,
                new TransferPostedV1(transfer.Id, journal.Id, source.Id, destination.Id, amount.MinorUnits, amount.Currency.Code)),
            context.TraceParent);

        var body = new TransferResponse(
            transfer.Id, Names.Of(kind), Names.Of(status), source.Id, destination.Id, amount.MinorUnits, amount.Currency.Code,
            reference, RejectionCode: null, reverses, journal.Id, context.TraceId, now);
        return new StoredResponse(201, JsonSerializer.Serialize(body, LedgerJson.Options), transfer.Id);
    }

    private async Task<CommandResult> MeasureAsync<TRequest>(
        CommandContext context, string operation, TRequest canonical, Func<ILedgerSession, CancellationToken, Task<StoredResponse>> work, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await executor.ExecuteAsync(context, operation, canonical, work, cancellationToken);
        if (!result.Replayed)
        {
            var reason = result.IsSuccess ? "none" : JsonSerializer.Deserialize<Problem>(result.Body, LedgerJson.Options)!.Code;
            metrics.TransferDecided(result.IsSuccess ? "posted" : "rejected", reason, Stopwatch.GetElapsedTime(started));
        }

        return result;
    }

    private static void AddReferenceError(Dictionary<string, string> errors, string field, string value)
    {
        if (value.Length > MaxReferenceLength || value.Any(char.IsControl))
        {
            errors[field] = $"At most {MaxReferenceLength} characters, without control characters.";
        }
    }
}
