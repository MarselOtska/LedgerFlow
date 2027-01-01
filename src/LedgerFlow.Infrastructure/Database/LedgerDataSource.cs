using Npgsql;

namespace LedgerFlow.Infrastructure.Database;

public static class LedgerDataSource
{
    /// <summary>
    /// Server-side limits travel with the connection, so a stuck lock holder or a lost client cannot block an account
    /// for longer than these values.
    /// </summary>
    public static NpgsqlDataSource Create(string connectionString, string applicationName)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = applicationName,
            Options = "-c lock_timeout=5s -c statement_timeout=15s -c idle_in_transaction_session_timeout=10s -c timezone=UTC",
            Timeout = 5,
            MaxAutoPrepare = 64,
        };
        return NpgsqlDataSource.Create(settings);
    }
}
