using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Reference scan request pointing at a server-allowlisted payload store and object key.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScanReferenceRequest
{
    public string StoreName { get; init; } = string.Empty;

    public string ObjectKey { get; init; } = string.Empty;

    public string? ExpectedVersion { get; init; }

    public long? ExpectedLength { get; init; }

    public ScanEngineOptions? Options { get; init; }
}
