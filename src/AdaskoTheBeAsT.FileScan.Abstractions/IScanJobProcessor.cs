using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public interface IScanJobProcessor
{
    Task<JobProcessingOutcome> ProcessAsync(
        IScanJobLease lease,
        CancellationToken cancellationToken = default);
}
