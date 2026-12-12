using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Aggregate health and version report for all active scan engines hosted by a service.
/// </summary>
public sealed record EnginesStatusResponse
{
    public IReadOnlyList<ScanEngineHealth> Engines { get; init; } = [];

    public DateTimeOffset CheckedAtUtc { get; init; }

    [JsonIgnore]
    public bool AllHealthy => Engines.Count > 0 && Engines.All(static e => e.IsHealthy);
}
