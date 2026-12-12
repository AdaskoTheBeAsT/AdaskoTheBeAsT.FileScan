using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanInvalidObjectKeyException : FileScanException
{
    public FileScanInvalidObjectKeyException()
        : base("The supplied FileScan payload object key is invalid or outside the configured store boundary.")
    {
    }

    public FileScanInvalidObjectKeyException(string message)
        : base(message)
    {
    }

    public FileScanInvalidObjectKeyException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanInvalidObjectKeyException(
        string storeName,
        string objectKey,
        string reason)
        : base($"Object key '{objectKey}' is invalid for store '{storeName}': {reason}")
    {
        StoreName = storeName;
        ObjectKey = objectKey;
    }

    public string? StoreName { get; }

    public string? ObjectKey { get; }
}
