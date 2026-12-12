using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Bounded temp-directory spooler with thread-safe capacity admission and lock-free read handles.
/// </summary>
public sealed class FileScanSpoolManager : ISpoolCapacityMonitor
{
    private const string SpoolFilePrefix = "filescan-spool-";
    private const string SpoolFileSuffix = ".tmp";
    private const int CopyBufferSize = 128 * 1024;

    private readonly FileScanSpoolOptions _options;
    private readonly Lock _gate = new();
    private long _reservedBytes;
    private int _activeSpools;

    public FileScanSpoolManager(IOptions<FileScanSpoolOptions>? options = null)
    {
        _options = options?.Value ?? new FileScanSpoolOptions();
        _options.Validate();
    }

    public string TempDirectory => _options.TempDirectory;

    public int MaxInMemoryScanBytes => _options.MaxInMemoryScanBytes;

    public long SpoolBudgetBytes => _options.SpoolBudgetBytes;

    public long AvailableSpoolBytes
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(0L, _options.SpoolBudgetBytes - _reservedBytes);
            }
        }
    }

    public int ActiveSpools
    {
        get
        {
            lock (_gate)
            {
                return _activeSpools;
            }
        }
    }

    public int MaxConcurrentSpools => _options.MaxConcurrentSpools;

    public bool HasCapacity(long requiredBytes)
    {
        var needed = Math.Max(0L, requiredBytes);
        lock (_gate)
        {
            return _activeSpools < _options.MaxConcurrentSpools
                   && (_options.SpoolBudgetBytes - _reservedBytes) >= needed;
        }
    }

    public int CleanupAbandonedSpoolFiles()
    {
        if (!_options.CleanupAbandonedSpoolFilesOnStartup
            || !Directory.Exists(_options.TempDirectory))
        {
            return 0;
        }

        return Directory
            .EnumerateFiles(
                _options.TempDirectory,
                $"{SpoolFilePrefix}*{SpoolFileSuffix}",
                SearchOption.TopDirectoryOnly)
            .Count(TryDeleteSilently);
    }

    public async Task<SpooledPayloadLease> SpoolAsync(
        Stream source,
        long? expectedLength,
        long maximumFileBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateExpectedLength(expectedLength, maximumFileBytes);

        var initialReservation = expectedLength ?? Math.Min(maximumFileBytes, _options.SpoolBudgetBytes);
        AcquireReservation(initialReservation);
        var currentReserved = initialReservation;

        Directory.CreateDirectory(_options.TempDirectory);
        var filePath = Path.Combine(
            _options.TempDirectory,
            $"{SpoolFilePrefix}{Guid.NewGuid():N}{SpoolFileSuffix}");

        try
        {
            var (totalWritten, updatedReserved) = await CopyToSpoolFileAsync(
                    source,
                    filePath,
                    expectedLength,
                    maximumFileBytes,
                    currentReserved,
                    cancellationToken)
                .ConfigureAwait(false);
            currentReserved = updatedReserved;

            if (currentReserved > totalWritten)
            {
                AdjustReservation(-(currentReserved - totalWritten));
                currentReserved = totalWritten;
            }

#pragma warning disable SCS0018, SEC0116 // Path is a fresh GUID file inside configured TempDirectory.
            var readHandle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
#pragma warning restore SCS0018, SEC0116

            return new SpooledPayloadLease(filePath, totalWritten, currentReserved, readHandle, ReleaseReservation);
        }
        catch
        {
            _ = TryDeleteSilently(filePath);
            ReleaseReservation(currentReserved);
            throw;
        }
    }

    private static void ValidateExpectedLength(
        long? expectedLength,
        long maximumFileBytes)
    {
        if (!expectedLength.HasValue)
        {
            return;
        }

        if (expectedLength.Value < 0)
        {
            throw new InvalidDataException("ExpectedLength cannot be negative.");
        }

        if (expectedLength.Value > maximumFileBytes)
        {
            throw new FileScanPayloadTooLargeException(maximumFileBytes, expectedLength.Value);
        }
    }

    private static bool TryDeleteSilently(string path)
    {
        try
        {
#pragma warning disable SCS0018, SEC0116 // Path is a randomly generated GUID file inside TempDirectory.
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
#pragma warning restore SCS0018, SEC0116
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Best-effort spool file cleanup failed for '{path}': {ex.Message}");
        }

        return false;
    }

    private static void ValidateRunningLength(
        long totalWritten,
        long? expectedLength,
        long maximumFileBytes)
    {
        if (totalWritten > maximumFileBytes)
        {
            throw new FileScanPayloadTooLargeException(maximumFileBytes, totalWritten);
        }

        if (expectedLength.HasValue
            && totalWritten > expectedLength.Value)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stream supplied more than the expected {expectedLength.Value} bytes."));
        }
    }

    private async Task<(long TotalWritten, long ReservedBytes)> CopyToSpoolFileAsync(
        Stream source,
        string filePath,
        long? expectedLength,
        long maximumFileBytes,
        long currentReserved,
        CancellationToken cancellationToken)
    {
        long totalWritten = 0;
#pragma warning disable CC0022, SCS0018, SEC0112, SEC0116 // Path is a fresh GUID file inside configured TempDirectory; disposed via await using below.
        var writer = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
#pragma warning restore CC0022, SCS0018, SEC0112, SEC0116
        await using (writer.ConfigureAwait(false))
        {
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalWritten += read;
                    ValidateRunningLength(totalWritten, expectedLength, maximumFileBytes);
                    if (totalWritten > currentReserved)
                    {
                        var delta = totalWritten - currentReserved;
                        ExpandReservation(delta);
                        currentReserved += delta;
                    }

                    await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        if (expectedLength.HasValue
            && totalWritten != expectedLength.Value)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stream ended after {totalWritten} bytes, expected {expectedLength.Value} bytes."));
        }

        return (totalWritten, currentReserved);
    }

    private void AcquireReservation(long requiredBytes)
    {
        var needed = Math.Max(0L, requiredBytes);
        lock (_gate)
        {
            var available = _options.SpoolBudgetBytes - _reservedBytes;
            if (_activeSpools >= _options.MaxConcurrentSpools
                || available < needed)
            {
                throw new FileScanStagingBusyException(
                    needed,
                    Math.Max(0L, available),
                    _activeSpools,
                    _options.MaxConcurrentSpools);
            }

            _activeSpools++;
            _reservedBytes += needed;
        }
    }

    private void ExpandReservation(long additionalBytes)
    {
        if (additionalBytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            var available = _options.SpoolBudgetBytes - _reservedBytes;
            if (available < additionalBytes)
            {
                throw new FileScanStagingBusyException(
                    additionalBytes,
                    Math.Max(0L, available),
                    _activeSpools,
                    _options.MaxConcurrentSpools);
            }

            _reservedBytes += additionalBytes;
        }
    }

    private void AdjustReservation(long deltaBytes)
    {
        lock (_gate)
        {
            _reservedBytes = Math.Max(0L, _reservedBytes + deltaBytes);
        }
    }

    private void ReleaseReservation(long reservedBytes)
    {
        lock (_gate)
        {
            _activeSpools = Math.Max(0, _activeSpools - 1);
            _reservedBytes = Math.Max(0L, _reservedBytes - Math.Max(0L, reservedBytes));
        }
    }
}
