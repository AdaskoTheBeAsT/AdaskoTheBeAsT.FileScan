using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// JSON request envelope for scanning a small byte payload via HTTP.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScanBytesRequest
{
    public byte[] Data { get; init; } = [];

    public ScanEngineOptions? Options { get; init; }
}
