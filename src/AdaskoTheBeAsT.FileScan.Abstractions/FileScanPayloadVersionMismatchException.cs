using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanPayloadVersionMismatchException : FileScanException
{
    public FileScanPayloadVersionMismatchException()
        : base("The FileScan payload object version did not match the expected version.")
    {
    }

    public FileScanPayloadVersionMismatchException(string message)
        : base(message)
    {
    }

    public FileScanPayloadVersionMismatchException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanPayloadVersionMismatchException(
        string storeName,
        string objectKey,
        string? expectedVersion,
        string? actualVersion)
        : base(
            $"Payload object '{objectKey}' in store '{storeName}' version mismatch: expected '{expectedVersion}', actual '{actualVersion}'.")
    {
        StoreName = storeName;
        ObjectKey = objectKey;
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }

    public string? StoreName { get; }

    public string? ObjectKey { get; }

    public string? ExpectedVersion { get; }

    public string? ActualVersion { get; }
}
