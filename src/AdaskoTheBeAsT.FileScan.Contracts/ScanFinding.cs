using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Engine-agnostic malware signature or rule match finding.
/// </summary>
public sealed record ScanFinding(
    string EngineName,
    string Identifier,
    string? Namespace = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyDictionary<string, string>? Metadata = null);
