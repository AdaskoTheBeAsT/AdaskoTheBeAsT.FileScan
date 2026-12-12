using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanStoreNotFoundException : FileScanException
{
    public FileScanStoreNotFoundException()
        : base("The requested FileScan payload store is not configured.")
    {
    }

    public FileScanStoreNotFoundException(string storeName)
        : base($"The requested FileScan payload store '{storeName}' is not configured.")
    {
        StoreName = storeName;
    }

    public FileScanStoreNotFoundException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public string? StoreName { get; }
}
