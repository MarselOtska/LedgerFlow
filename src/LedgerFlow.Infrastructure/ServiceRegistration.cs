using LedgerFlow.Application;
using LedgerFlow.Domain;
using LedgerFlow.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LedgerFlow.Infrastructure;

public static class ServiceRegistration
{
    /// <summary>Everything needed to change the ledger: the database, the transaction policy and the use cases.</summary>
    public static IServiceCollection AddLedger(this IServiceCollection services, string connectionString, string applicationName, IEnumerable<Currency> currencies)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new CurrencyCatalog(currencies));
        services.AddSingleton<LedgerMetrics>();
        services.AddSingleton(_ => LedgerDataSource.Create(connectionString, applicationName));
        services.AddSingleton<ILedgerSessionFactory, NpgsqlLedgerSessionFactory>();
        services.AddSingleton<ITransactionRunner, TransactionRunner>();
        services.AddSingleton<IdempotentExecutor>();
        services.AddSingleton<CreateAccountHandler>();
        services.AddSingleton<TransferHandler>();
        return services;
    }
}
