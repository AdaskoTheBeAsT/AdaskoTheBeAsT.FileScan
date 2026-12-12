using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Owns a single bounded temp spool file and its read-only <see cref="SafeFileHandle"/> for concurrent engine reads.
/// Disposing releases spool capacity and deletes the temp file.
/// </summary>
public sealed class SpooledPayloadLease : IDisposable
{
    private readonly Action<long> _releaseCallback;
    private readonly long _reservedBytes;
    private int _disposed;

    internal SpooledPayloadLease(
        string filePath,
        long length,
        long reservedBytes,
        SafeFileHandle readHandle,
        Action<long> releaseCallback)
    {
        FilePath = filePath;
        Length = length;
        _reservedBytes = reservedBytes;
        ReadHandle = readHandle;
        _releaseCallback = releaseCallback;
    }

    public string FilePath { get; }

    public long Length { get; }

    public SafeFileHandle ReadHandle { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
#pragma warning disable IDISP007 // SpooledPayloadLease exclusively owns the SafeFileHandle created by FileScanSpoolManager.
            ReadHandle.Dispose();
#pragma warning restore IDISP007
        }
        finally
        {
            TryDeleteFile(FilePath);
            _releaseCallback(_reservedBytes);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
#pragma warning disable SCS0018, SEC0116 // Path is a randomly generated GUID file inside the configured spool temp directory.
            if (File.Exists(path))
            {
                File.Delete(path);
            }
#pragma warning restore SCS0018, SEC0116
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Best-effort spool file delete failed for '{path}': {ex.Message}");
        }
    }
}
