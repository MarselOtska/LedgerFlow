namespace LedgerFlow.Application;

public static class Clock
{
    /// <summary>
    /// PostgreSQL stores microseconds and .NET counts in 100 ns ticks. Truncating here keeps the timestamp in a
    /// response equal to the one read back from the database.
    /// </summary>
    public static DateTimeOffset Now(this TimeProvider time)
    {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
