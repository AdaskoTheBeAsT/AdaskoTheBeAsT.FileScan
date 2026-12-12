namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Controls how <see cref="IReferenceScannerService"/> reads payloads from a configured store.
/// </summary>
public enum PayloadReadMode
{
    /// <summary>
    /// Default crash-safe mode: read sequentially into RAM or local temp spool via <see cref="IScanEngine.ScanStreamAsync"/>.
    /// Mandatory for network mounts (SMB/NFS/Azure Files/EFS) and remote cloud object stores.
    /// </summary>
    StreamToSpool = 0,

    /// <summary>
    /// Opt-in zero-copy mode for trusted node-local immutable volumes only (e.g., local SSD, Kubernetes
    /// <c>emptyDir</c>, or read-only Docker sidecar volume). Scans directly via <see cref="IScanEngine.ScanLocalFileAsync"/>.
    /// </summary>
    DirectLocalFilePath = 1,
}
