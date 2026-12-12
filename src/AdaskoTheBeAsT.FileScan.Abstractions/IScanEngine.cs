using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Pluggable malware/content scan engine abstraction (in-process YARA-X, remote YARA-X, ClamAV, or composite).
/// </summary>
public interface IScanEngine
{
    /// <summary>Stable engine identifier (for example <c>yarax</c>, <c>yarax-remote</c>, <c>clamav</c>, <c>composite</c>).</summary>
    string EngineName { get; }

    /// <summary>Maximum payload size in bytes accepted by this engine.</summary>
    long MaximumFileBytes { get; }

    /// <summary>
    /// Indicates whether the engine can scan a trusted canonical local file path directly without streaming bytes
    /// (for example in-process YARA-X mmap or ClamAV <c>:ro</c> mounted <c>zSCAN</c>).
    /// </summary>
    bool SupportsTrustedLocalFilePath { get; }

    /// <summary>Checks engine readiness and active signature/rule version metadata without throwing on engine faults.</summary>
    Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans the supplied <paramref name="source"/> stream without disposing it.
    /// When <paramref name="expectedLength"/> is provided, verifies that the stream supplies exactly that many bytes.
    /// </summary>
    Task<ScanEngineResult> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans a validated canonical local file path directly when <see cref="SupportsTrustedLocalFilePath"/> is <see langword="true"/>,
    /// or opens and streams it safely otherwise.
    /// </summary>
    Task<ScanEngineResult> ScanLocalFileAsync(
        string trustedCanonicalPath,
        long expectedLength,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);
}
