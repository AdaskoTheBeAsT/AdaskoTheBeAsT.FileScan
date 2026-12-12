using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Optional per-scan overrides propagated to one or more <c>IScanEngine</c> implementations.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScanEngineOptions
{
    public int? TimeoutSeconds { get; init; }

    public bool? IncludeTags { get; init; }

    public bool? IncludeMetadata { get; init; }

    public bool? IncludePatterns { get; init; }

    public bool? FastScan { get; init; }

    public int? MaxMatchesPerPattern { get; init; }

    public IReadOnlyDictionary<string, string>? EngineParameters { get; init; }
}
