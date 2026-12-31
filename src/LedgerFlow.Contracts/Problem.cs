using System.Text.Json;
using System.Text.Json.Serialization;

namespace LedgerFlow.Contracts;

/// <summary>An RFC 9457 problem document. Extension members are flattened to the top level.</summary>
public sealed record Problem(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code,
    Guid? TransferId = null,
    string? TraceId = null,
    IReadOnlyDictionary<string, string>? Errors = null)
{
    public static Problem Create(string code, string title, int status, string detail, IReadOnlyDictionary<string, string>? errors = null) =>
        new($"urn:ledgerflow:problem:{code.Replace('_', '-')}", title, status, detail, code, Errors: errors);
}

public static class LedgerJson
{
    /// <summary>One set of options for API responses, stored idempotent responses and event payloads.</summary>
    public static readonly JsonSerializerOptions Options = Freeze(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    private static JsonSerializerOptions Freeze(JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
