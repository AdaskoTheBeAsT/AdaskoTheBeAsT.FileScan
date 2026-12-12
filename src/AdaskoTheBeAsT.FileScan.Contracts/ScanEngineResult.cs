using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Structured scan outcome produced by a single engine (or aggregated composite engine).
/// </summary>
public sealed record ScanEngineResult(
    string EngineName,
    ScanVerdict Verdict,
    long ScannedBytes,
    string? EngineVersion,
    string? RulesOrDatabaseVersion,
    IReadOnlyList<ScanFinding> Findings,
    ScanFailureCode FailureCode = ScanFailureCode.None,
    TimeSpan Duration = default,
    string? ErrorMessage = null,
    IReadOnlyList<ScanEngineResult>? SubResults = null);
