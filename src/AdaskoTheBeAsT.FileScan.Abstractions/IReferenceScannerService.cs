using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public interface IReferenceScannerService
{
    Task<ReferenceScanResult> ScanReferenceAsync(
        ScanReferenceRequest request,
        CancellationToken cancellationToken = default);
}
