using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public interface IFileScanAccessTokenProvider
{
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}
