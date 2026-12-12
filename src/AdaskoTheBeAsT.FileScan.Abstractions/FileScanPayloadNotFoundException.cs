using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanPayloadNotFoundException : FileScanException
{
    public FileScanPayloadNotFoundException()
        : base("The requested FileScan payload object was not found.")
    {
    }

    public FileScanPayloadNotFoundException(string message)
        : base(message)
    {
    }

    public FileScanPayloadNotFoundException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanPayloadNotFoundException(
        string storeName,
        string objectKey)
        : base($"Payload object '{objectKey}' was not found in store '{storeName}'.")
    {
        StoreName = storeName;
        ObjectKey = objectKey;
    }

    public string? StoreName { get; }

    public string? ObjectKey { get; }
}
