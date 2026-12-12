namespace AdaskoTheBeAsT.FileScan.Engine.Composite;

/// <summary>
/// Configuration options for <see cref="CompositeScanEngine"/>.
/// </summary>
public sealed class CompositeEngineOptions
{
    public const string DefaultSectionName = "FileScan:Engines:Composite";

    public const string DefaultEngineName = "composite";

    public const int DefaultInMemoryThresholdBytes = 4 * 1024 * 1024;

    public string EngineName { get; set; } = DefaultEngineName;

    /// <summary>
    /// Payloads up to this size are buffered once in memory so every child engine reads an independent
    /// <c>MemoryStream</c> view with zero disk I/O. Larger payloads are spooled once to disk and read via
    /// lock-free <c>RandomAccess</c> views or direct canonical paths.
    /// </summary>
    public int InMemoryThresholdBytes { get; set; } = DefaultInMemoryThresholdBytes;

    /// <summary>
    /// When <see langword="false"/> (default, recommended), an <c>Incomplete</c> or <c>Failed</c> verdict from
    /// one engine lets sibling engines finish so a true <c>Infected</c> verdict is never masked by a transient fault.
    /// An <c>Infected</c> verdict always short-circuits sibling engines immediately.
    /// </summary>
    public bool CancelOnFirstNonClean { get; set; }
}
