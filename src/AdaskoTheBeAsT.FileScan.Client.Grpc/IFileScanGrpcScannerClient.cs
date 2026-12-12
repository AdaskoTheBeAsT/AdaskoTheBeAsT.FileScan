using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public interface IFileScanGrpcScannerClient
{
    Task<EnginesStatusResponse> GetEnginesStatusAsync(CancellationToken cancellationToken = default);

    Task<ScanResponse> ScanBytesAsync(
        ReadOnlyMemory<byte> data,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<ScanResponse> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<ReferenceScanResult> ScanReferenceAsync(
        ScanReferenceRequest request,
        CancellationToken cancellationToken = default);
}
