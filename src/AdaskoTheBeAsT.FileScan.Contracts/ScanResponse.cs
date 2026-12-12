using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Unified response payload for direct byte and stream scanning over HTTP or gRPC.
/// </summary>
public sealed record ScanResponse
{
    public ScanVerdict Verdict { get; init; }

    public long ScannedBytes { get; init; }

    public double DurationMilliseconds { get; init; }

    public IReadOnlyList<ScanEngineResult> Engines { get; init; } = [];

    public ScanFailureCode FailureCode { get; init; }

    public string? ErrorMessage { get; init; }

    [JsonIgnore]
    public bool IsMatch => Verdict == ScanVerdict.Infected;
}
