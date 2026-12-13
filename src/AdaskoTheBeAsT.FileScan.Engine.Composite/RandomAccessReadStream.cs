using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AdaskoTheBeAsT.FileScan.Engine.Composite;

/// <summary>
/// Lock-free read-only <see cref="Stream"/> backed by a shared <see cref="SafeFileHandle"/> via <see cref="RandomAccess"/>.
/// Allows multiple scan engines to stream the same spooled file concurrently without duplicating data on disk or contending on file offsets.
/// Does not dispose the underlying <see cref="SafeFileHandle"/>.
/// </summary>
internal sealed class RandomAccessReadStream : Stream
{
    private readonly SafeFileHandle _handle;
    private long _position;

    public RandomAccessReadStream(
        SafeFileHandle handle,
        long length)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        _handle = handle;
        Length = length;
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length { get; }

    public override long Position
    {
        get
        {
            return _position;
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Length);
            _position = value;
        }
    }

    public override void Flush()
    {
        // Read-only view; nothing to flush.
    }

    public override int Read(
        byte[] buffer,
        int offset,
        int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty
            || _position >= Length)
        {
            return 0;
        }

        var remaining = Length - _position;
        var toRead = remaining < buffer.Length ? (int)remaining : buffer.Length;
        var bytesRead = RandomAccess.Read(_handle, buffer[..toRead], _position);
        _position += bytesRead;
        return bytesRead;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty
            || _position >= Length)
        {
            return 0;
        }

        var remaining = Length - _position;
        var toRead = remaining < buffer.Length ? (int)remaining : buffer.Length;
        var bytesRead = await RandomAccess
            .ReadAsync(_handle, buffer[..toRead], _position, cancellationToken)
            .ConfigureAwait(false);
        _position += bytesRead;
        return bytesRead;
    }

    public override long Seek(
        long offset,
        SeekOrigin origin)
    {
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        ArgumentOutOfRangeException.ThrowIfNegative(next);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(next, Length);
        _position = next;
        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(
        byte[] buffer,
        int offset,
        int count) =>
        throw new NotSupportedException();
}
