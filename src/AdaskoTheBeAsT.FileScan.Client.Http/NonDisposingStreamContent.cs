using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

internal sealed class NonDisposingStreamContent : HttpContent
{
    private const int BufferSize = 81920;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "Caller retains ownership of the input stream.")]
    private readonly Stream _source;

    private readonly long? _expectedLength;

    public NonDisposingStreamContent(
        Stream source,
        long? expectedLength = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _expectedLength = expectedLength;
    }

    protected override Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var buffer = new byte[BufferSize];
        long totalWritten = 0;

        while (true)
        {
            var read = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalWritten += read;
            if (_expectedLength.HasValue
                && totalWritten > _expectedLength.Value)
            {
                throw new InvalidDataException("Stream yielded more bytes than declared expectedLength.");
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (_expectedLength.HasValue
            && totalWritten != _expectedLength.Value)
        {
            throw new InvalidDataException("Stream ended before yielding declared expectedLength bytes.");
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        if (_expectedLength.HasValue)
        {
            length = _expectedLength.Value;
            return true;
        }

        if (_source.CanSeek)
        {
            length = Math.Max(0, _source.Length - _source.Position);
            return true;
        }

        length = 0;
        return false;
    }
}
