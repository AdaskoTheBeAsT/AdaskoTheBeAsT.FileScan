using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanTransientStorageException : FileScanException
{
    public FileScanTransientStorageException()
        : base("The FileScan payload store encountered a transient failure.")
    {
    }

    public FileScanTransientStorageException(string message)
        : base(message)
    {
    }

    public FileScanTransientStorageException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanTransientStorageException(
        string storeName,
        string objectKey,
        string message,
        Exception? innerException = null)
        : base(message, innerException!)
    {
        StoreName = storeName;
        ObjectKey = objectKey;
    }

    public string? StoreName { get; }

    public string? ObjectKey { get; }
}
