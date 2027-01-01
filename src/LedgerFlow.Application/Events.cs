using System.Text.Json;
using LedgerFlow.Contracts;

namespace LedgerFlow.Application;

public static class Events
{
    public static EventEnvelope Create<T>(string type, CommandContext context, Guid aggregateId, DateTimeOffset now, T data) =>
        Create(type, context.Caller.TenantId, context.TraceId, aggregateId, now, data);

    public static EventEnvelope Create<T>(string type, string tenantId, string? correlationId, Guid aggregateId, DateTimeOffset now, T data) =>
        new(Guid.CreateVersion7(now), type, 1, tenantId, aggregateId, correlationId, now,
            JsonSerializer.SerializeToElement(data, LedgerJson.Options));
}
