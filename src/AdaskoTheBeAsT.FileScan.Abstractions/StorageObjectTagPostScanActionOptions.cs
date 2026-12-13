namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Configuration for optional opt-in object tag/metadata post-scan writes via any Layer 0
/// <see cref="AdaskoTheBeAsT.Storage.Abstractions.IObjectTagStorage"/> backend.
/// Disabled by default (<see cref="Enabled"/> = <see langword="false"/>) to keep worker permissions read-only.
/// </summary>
public sealed class StorageObjectTagPostScanActionOptions
{
    public const string DefaultSectionName = "FileScan:StorageTagActions";

    public bool Enabled { get; set; }

    public string ActionName { get; set; } = string.Empty;

    public string StoreName { get; set; } = string.Empty;

    public string VerdictTagKey { get; set; } = BrokerHeaderNames.Verdict;

    public string EngineVersionsTagKey { get; set; } = BrokerHeaderNames.EngineVersions;

    public string ScannedAtTagKey { get; set; } = BrokerHeaderNames.ScannedAtUtc;
}
