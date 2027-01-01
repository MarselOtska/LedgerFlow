using LedgerFlow.Infrastructure.Database;
using LedgerFlow.Tests;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace LedgerFlow.Tests;

/// <summary>One real PostgreSQL per test assembly. Tests stay independent because each one uses its own tenant.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine")
        .WithCommand("-c", "max_connections=300", "-c", "deadlock_timeout=200ms")
        .Build();

    public string OwnerConnectionString { get; private set; } = "";

    /// <summary>The login the application uses. It has no privileges beyond ledgerflow_app.</summary>
    public string ServiceConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        OwnerConnectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { IncludeErrorDetail = true }.ConnectionString;
        ServiceConnectionString = new NpgsqlConnectionStringBuilder(OwnerConnectionString)
        {
            Username = "ledgerflow_service",
            Password = "test-'only'-password",
            MaxPoolSize = 120,
        }.ConnectionString;
        await DatabaseMigrator.MigrateAsync(OwnerConnectionString, ServiceConnectionString, TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
