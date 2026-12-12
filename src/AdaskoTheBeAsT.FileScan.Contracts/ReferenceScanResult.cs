using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Result of scanning an object stored in a configured payload store.
/// </summary>
public sealed record ReferenceScanResult
{
    public string StoreName { get; init; } = string.Empty;

    public string ObjectKey { get; init; } = string.Empty;

    public string? ScannedVersion { get; init; }

    public long ScannedBytes { get; init; }

    public ScanVerdict Verdict { get; init; }

    public IReadOnlyList<ScanEngineResult> Engines { get; init; } = [];

    public ScanFailureCode FailureCode { get; init; }

    public string? ErrorMessage { get; init; }

    public DateTimeOffset CompletedAtUtc { get; init; }

    [JsonIgnore]
    public bool IsMatch => Verdict == ScanVerdict.Infected;
}
