using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LedgerFlow.Infrastructure.Database;

/// <summary>
/// Runs as the schema owner, once, before the application starts. The application itself connects with the service
/// login created here, which holds nothing but membership in ledgerflow_app.
/// </summary>
public static class DatabaseMigrator
{
    public static async Task MigrateAsync(string ownerConnectionString, string serviceConnectionString, CancellationToken cancellationToken)
    {
        var options = new DbContextOptionsBuilder<LedgerDbContext>()
            .UseNpgsql(ownerConnectionString, o => o.MigrationsHistoryTable(LedgerDbContext.MigrationsTable, LedgerDbContext.Schema))
            .Options;
        await using (var context = new LedgerDbContext(options))
        {
            await context.Database.MigrateAsync(cancellationToken);
        }

        var service = new NpgsqlConnectionStringBuilder(serviceConnectionString);
        if (string.IsNullOrEmpty(service.Username) || string.IsNullOrEmpty(service.Password))
        {
            throw new InvalidOperationException("The service connection string needs a username and a password.");
        }

        await using var connection = new NpgsqlConnection(ownerConnectionString);
        await connection.OpenAsync(cancellationToken);

        // CREATE ROLE takes no parameters, so PostgreSQL does the quoting through format().
        await using var compose = new NpgsqlCommand("""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = $1)
                THEN format('ALTER ROLE %I LOGIN PASSWORD %L', $1, $2)
                ELSE format('CREATE ROLE %I LOGIN PASSWORD %L', $1, $2) END || format('; GRANT ledgerflow_app TO %I', $1)
            """, connection)
        {
            Parameters = { new NpgsqlParameter<string> { TypedValue = service.Username }, new NpgsqlParameter<string> { TypedValue = service.Password } },
        };
        var statement = (string)(await compose.ExecuteScalarAsync(cancellationToken))!;
#pragma warning disable CA2100 // Both values were quoted by format() above.
        await using var apply = new NpgsqlCommand(statement, connection);
#pragma warning restore CA2100
        await apply.ExecuteNonQueryAsync(cancellationToken);
    }
}
