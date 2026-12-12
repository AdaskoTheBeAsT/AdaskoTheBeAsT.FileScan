using System;
using System.Globalization;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanPayloadTooLargeException : FileScanException
{
    public FileScanPayloadTooLargeException()
        : base("The payload exceeded the maximum allowed scan size.")
    {
    }

    public FileScanPayloadTooLargeException(string message)
        : base(message)
    {
    }

    public FileScanPayloadTooLargeException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanPayloadTooLargeException(
        long maximumBytes,
        long actualBytes)
        : base(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Payload size {actualBytes} bytes exceeds maximum allowed {maximumBytes} bytes."))
    {
        MaximumBytes = maximumBytes;
        ActualBytes = actualBytes;
    }

    public long MaximumBytes { get; }

    public long ActualBytes { get; }
}
