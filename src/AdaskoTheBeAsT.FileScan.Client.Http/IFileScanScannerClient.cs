using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public interface IFileScanScannerClient
{
    Task<EnginesStatusResponse> GetEnginesStatusAsync(CancellationToken cancellationToken = default);

    Task<ScanResponse> ScanBytesAsync(
        ReadOnlyMemory<byte> data,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans the supplied <paramref name="source"/> stream over HTTP without disposing it.
    /// When <paramref name="expectedLength"/> is provided, verifies that the stream supplies exactly that many bytes.
    /// </summary>
    Task<ScanResponse> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<ReferenceScanResult> ScanReferenceAsync(
        ScanReferenceRequest request,
        CancellationToken cancellationToken = default);
}
