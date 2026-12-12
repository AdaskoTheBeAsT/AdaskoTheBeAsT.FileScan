using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public interface IFileScanGrpcAccessTokenProvider
{
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}
