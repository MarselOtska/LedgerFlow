using System.Text.Json;
using LedgerFlow.Contracts;
using LedgerFlow.Domain;

namespace LedgerFlow.Application;

public sealed class CreateAccountHandler(IdempotentExecutor executor, CurrencyCatalog currencies, TimeProvider time)
{
    public const string Operation = "account.create";
    public const int MaxNameLength = 80;

    public Task<CommandResult> HandleAsync(CommandContext context, CreateAccountRequest request, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        var currency = currencies.Find(request.Currency);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = $"A name of 1 to {MaxNameLength} characters is required.";
        }

        if (currency is null)
        {
            errors["currency"] = "The currency is not supported by this ledger.";
        }

        if (request.OpeningBalanceMinor is < 0 or > TransferRules.MaxAmountMinor)
        {
            errors["openingBalanceMinor"] = $"The opening balance must be between 0 and {TransferRules.MaxAmountMinor} minor units.";
        }

        if (currency is null || errors.Count > 0)
        {
            throw new RequestRefusedException(Problems.Validation(errors));
        }

        var canonical = new { name, currency = currency.Code, openingBalanceMinor = request.OpeningBalanceMinor };
        return executor.ExecuteAsync(context, Operation, canonical,
            (session, token) => OpenAsync(session, context, name, new Money(request.OpeningBalanceMinor, currency), token), cancellationToken);
    }

    private async Task<StoredResponse> OpenAsync(ILedgerSession session, CommandContext context, string name, Money opening, CancellationToken cancellationToken)
    {
        var tenant = context.Caller.TenantId;
        var now = time.Now();
        var id = Guid.CreateVersion7(now);
        var ledger = await session.EnsureLedgerAsync(tenant, opening.Currency, cancellationToken);

        session.OpenAccount(new NewAccount(id, ledger.LedgerId, tenant, name, opening.Currency, now));
        if (opening.IsPositive)
        {
            // The funding account is locked like any other. Its total is a real balance, not a counter on the side.
            var locked = await session.LockAccountsAsync(tenant, [ledger.FundingAccountId], cancellationToken);
            if (long.MaxValue - opening.MinorUnits < locked[ledger.FundingAccountId].PostedDebits)
            {
                throw new RequestRefusedException(Problems.Invalid("openingBalanceMinor", "The funding account cannot issue any more simulated money."));
            }

            session.PostJournal(
                JournalEntry.Movement(JournalKind.Opening, "Opening balance", ledger.FundingAccountId, id, opening),
                tenant, transferId: null, now);
        }

        session.Enqueue(Events.Create(EventTypes.AccountCreated, context, id, now,
            new AccountCreatedV1(id, opening.Currency.Code, opening.MinorUnits)), context.TraceParent);
        session.AppendAudit(new AuditEntry(tenant, context.Caller.Name, Operation, "account", id, context.TraceId, now));

        var body = new AccountResponse(
            id, name, Names.Of(AccountKind.Customer), Names.Of(AccountStatus.Active), opening.Currency.Code,
            Names.Of(AccountKind.Customer.NormalSide), opening.MinorUnits, 0, opening.MinorUnits, opening.IsPositive ? 1 : 0, now);
        return new StoredResponse(201, JsonSerializer.Serialize(body, LedgerJson.Options), id);
    }
}
