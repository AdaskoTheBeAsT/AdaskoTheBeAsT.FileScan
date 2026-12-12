namespace AdaskoTheBeAsT.FileScan.Engine.ClamAV;

/// <summary>
/// Configuration options for <see cref="ClamAvScanEngine"/>.
/// </summary>
public sealed class ClamAvEngineOptions
{
    public const string DefaultSectionName = "FileScan:Engines:ClamAv";

    public const string DefaultEngineName = "clamav";

    public string EngineName { get; set; } = DefaultEngineName;

    /// <summary>
    /// Optional explicit read-only local mount root matching <c>ClamAvClientOptions.LocalMount.LocalRootDirectory</c>.
    /// When set (or inferred from <c>ClamAvClientOptions</c>), <see cref="ClamAvScanEngine.ScanLocalFileAsync"/>
    /// dispatches files located inside this root via zero-copy <c>zSCAN</c>/<c>zCONTSCAN</c> instead of <c>zINSTREAM</c>.
    /// </summary>
    public string? LocalMountRootDirectory { get; set; }
}
