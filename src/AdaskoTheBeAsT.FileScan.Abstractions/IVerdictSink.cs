using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Publishes <see cref="ScanJobResult"/> verdicts to a server-configured broker topic/queue/stream or webhook endpoint.
/// </summary>
public interface IVerdictSink
{
    string SinkName { get; }

    Task PublishAsync(
        ScanJobResult result,
        VerdictPublishContext? context = null,
        CancellationToken cancellationToken = default);
}
