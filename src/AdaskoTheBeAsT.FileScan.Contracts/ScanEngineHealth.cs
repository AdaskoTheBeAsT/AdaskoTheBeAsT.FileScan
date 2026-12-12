using System;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Health and version snapshot reported by a scan engine.
/// </summary>
public sealed record ScanEngineHealth(
    string EngineName,
    bool IsHealthy,
    string? EngineVersion = null,
    string? RulesOrDatabaseVersion = null,
    string? Description = null,
    DateTimeOffset? CheckedAtUtc = null);
