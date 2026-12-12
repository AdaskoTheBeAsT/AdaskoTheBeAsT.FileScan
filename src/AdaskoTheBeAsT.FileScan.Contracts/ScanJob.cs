using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Claim-check scan job message consumed from a broker queue, stream, or subscription.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScanJob
{
    public required string JobId { get; init; }

    public string? CorrelationId { get; init; }

    public required string StoreName { get; init; }

    public required string ObjectKey { get; init; }

    public string? ExpectedVersion { get; init; }

    public long? ExpectedLength { get; init; }

    public ScanEngineOptions? Options { get; init; }

    public string? ReplySinkName { get; init; }
}
