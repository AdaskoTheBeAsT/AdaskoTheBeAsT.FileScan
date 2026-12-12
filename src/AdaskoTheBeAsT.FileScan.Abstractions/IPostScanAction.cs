using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Optional, opt-in post-scan side effect (such as writing cloud object scan tags).
/// Disabled by default to preserve read-only least privilege on quarantine stores.
/// </summary>
public interface IPostScanAction
{
    string ActionName { get; }

    bool CanHandle(string storeName);

    Task ExecuteAsync(
        ScanJob job,
        ScanJobResult result,
        CancellationToken cancellationToken = default);
}
