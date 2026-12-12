using System;
using System.Globalization;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanStagingBusyException : FileScanException
{
    public FileScanStagingBusyException()
        : base("Spool staging capacity is currently exhausted.")
    {
    }

    public FileScanStagingBusyException(string message)
        : base(message)
    {
    }

    public FileScanStagingBusyException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanStagingBusyException(
        long requiredBytes,
        long availableBytes,
        int activeSpools,
        int maxConcurrentSpools)
        : base(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Spool capacity exhausted (required={requiredBytes} B, available={availableBytes} B, active={activeSpools}/{maxConcurrentSpools})."))
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
        ActiveSpools = activeSpools;
        MaxConcurrentSpools = maxConcurrentSpools;
    }

    public long RequiredBytes { get; }

    public long AvailableBytes { get; }

    public int ActiveSpools { get; }

    public int MaxConcurrentSpools { get; }
}
