using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Opt-in capability interface implemented by <see cref="IScanEngine"/> adapters that support
/// live rule or signature database reloads without process restart (ISP/OCP).
/// </summary>
public interface IReloadableScanEngine
{
    /// <summary>Triggers an engine signature or rule reload and returns post-reload engine health.</summary>
    Task<ScanEngineHealth> ReloadAsync(CancellationToken cancellationToken = default);
}
