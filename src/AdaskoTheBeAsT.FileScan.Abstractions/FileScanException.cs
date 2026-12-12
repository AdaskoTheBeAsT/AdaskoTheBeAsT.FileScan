using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public class FileScanException : Exception
{
    public FileScanException()
        : base("A FileScan operation failed.")
    {
    }

    public FileScanException(string message)
        : base(message)
    {
    }

    public FileScanException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }
}
