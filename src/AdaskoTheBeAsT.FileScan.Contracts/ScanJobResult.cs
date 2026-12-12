using System;
using System.Collections.Generic;
using System.Text;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Completed verdict envelope published to a broker verdict sink or HTTPS webhook.
/// </summary>
public sealed record ScanJobResult
{
    public required string JobId { get; init; }

    public string? CorrelationId { get; init; }

    public required string StoreName { get; init; }

    public required string ObjectKey { get; init; }

    public string? ScannedVersion { get; init; }

    public long ScannedBytes { get; init; }

    public required ScanVerdict Verdict { get; init; }

    public IReadOnlyList<ScanEngineResult> Engines { get; init; } = [];

    public ScanFailureCode FailureCode { get; init; }

    public string? ErrorMessage { get; init; }

    public DateTimeOffset CompletedAtUtc { get; init; }

    /// <summary>
    /// Formats a compact, deterministic summary of participating engines and their rule/signature versions
    /// (for example <c>yarax:42,clamav:27541</c>) suitable for broker headers and cloud object tags.
    /// </summary>
    public string? GetEngineVersionsSummary()
    {
        if (Engines.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var engine in Engines)
        {
            if (string.IsNullOrWhiteSpace(engine.EngineName))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(',');
            }

            sb.Append(engine.EngineName.Trim());
            if (!string.IsNullOrWhiteSpace(engine.RulesOrDatabaseVersion))
            {
                sb.Append(':');
                sb.Append(engine.RulesOrDatabaseVersion.Trim());
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }
}
