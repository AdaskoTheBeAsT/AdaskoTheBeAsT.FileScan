using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Adapts any Layer 0 <see cref="IReadStorage"/> (from <c>AdaskoTheBeAsT.Storage.*</c>)
/// to <see cref="IPayloadStore"/>.
/// </summary>
public sealed class StoragePayloadStoreAdapter : IPayloadStore
{
    private readonly IReadStorage _storage;

    public StoragePayloadStoreAdapter(IReadStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (string.IsNullOrWhiteSpace(storage.StoreName))
        {
            throw new ArgumentException("Storage StoreName cannot be null or whitespace.", nameof(storage));
        }

        _storage = storage;
    }

    public IReadStorage InnerStorage => _storage;

    public string StoreName => _storage.StoreName;

    public PayloadReadMode ReadMode =>
        _storage is ILocalFileStorage { SupportsDirectLocalPath: true }
            ? PayloadReadMode.DirectLocalFilePath
            : PayloadReadMode.StreamToSpool;

    public async Task<PayloadMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var meta = await _storage.GetMetadataAsync(objectKey, cancellationToken).ConfigureAwait(false);
            return new PayloadMetadata(
                meta.Length ?? 0L,
                meta.Version,
                meta.Sha256);
        }
        catch (StorageException ex)
        {
            throw MapException(objectKey, expectedVersion: null, ex);
        }
    }

    public async Task<(Stream Stream, PayloadMetadata Metadata)> OpenReadAsync(
        string objectKey,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new StorageReadRequest(objectKey, Range: null, IfMatch: expectedVersion);
            var result = await _storage.OpenReadAsync(request, cancellationToken).ConfigureAwait(false);
            var length = result.Length
                         ?? result.Metadata?.Length
                         ?? (result.Content.CanSeek ? result.Content.Length : 0L);
            var metadata = new PayloadMetadata(
                length,
                result.Version ?? result.Metadata?.Version,
                result.Metadata?.Sha256);
            Stream ownedStream = new StorageResultOwnedStream(result);
            return (ownedStream, metadata);
        }
        catch (StorageException ex)
        {
            throw MapException(objectKey, expectedVersion, ex);
        }
    }

    public bool TryResolveTrustedLocalPath(
        string objectKey,
        out string fullPath)
    {
        if (_storage is ILocalFileStorage { SupportsDirectLocalPath: true } local)
        {
            try
            {
                return local.TryResolveTrustedLocalPath(objectKey, out fullPath);
            }
            catch (StorageException ex)
            {
                throw MapException(objectKey, expectedVersion: null, ex);
            }
        }

        fullPath = string.Empty;
        return false;
    }

    private Exception MapException(
        string objectKey,
        string? expectedVersion,
        StorageException ex) =>
        ex.Error switch
        {
            StorageError.NotFound => new FileScanPayloadNotFoundException(StoreName, objectKey),
            StorageError.InvalidObjectKey or StorageError.InvalidRequest =>
                new FileScanInvalidObjectKeyException(StoreName, objectKey, ex.Message),
            StorageError.PreconditionFailed =>
                new FileScanPayloadVersionMismatchException(StoreName, objectKey, expectedVersion, actualVersion: null),
            _ => new FileScanTransientStorageException(StoreName, objectKey, ex.Message, ex),
        };

    private sealed class StorageResultOwnedStream : Stream
    {
        private readonly StorageReadResult _result;
        private readonly Stream _inner;
        private int _disposed;

        public StorageResultOwnedStream(StorageReadResult result)
        {
            _result = result;
            _inner = result.Content;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
#pragma warning disable IDISP007 // Stream takes exclusive ownership of the StorageReadResult lifecycle.
                await _result.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
#pragma warning disable IDISP007 // Stream takes exclusive ownership of the StorageReadResult lifecycle.
                _result.Dispose();
#pragma warning restore IDISP007
            }

            base.Dispose(disposing);
        }
    }
}
