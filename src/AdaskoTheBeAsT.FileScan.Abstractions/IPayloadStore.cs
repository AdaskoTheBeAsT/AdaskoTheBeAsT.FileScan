using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Server-allowlisted payload store (filesystem mount, Azure Blob, Amazon S3, or Google Cloud Storage).
/// </summary>
public interface IPayloadStore
{
    string StoreName { get; }

    PayloadReadMode ReadMode { get; }

    Task<PayloadMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default);

    Task<(Stream Stream, PayloadMetadata Metadata)> OpenReadAsync(
        string objectKey,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a validated canonical local file path ONLY when <see cref="ReadMode"/> is
    /// <see cref="PayloadReadMode.DirectLocalFilePath"/>. Remote or network-mounted stores must always return <see langword="false"/>.
    /// </summary>
    bool TryResolveTrustedLocalPath(
        string objectKey,
        out string fullPath);
}
