using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanVerdictSinkNotFoundException : FileScanException
{
    public FileScanVerdictSinkNotFoundException()
        : base("The requested FileScan verdict sink is not configured.")
    {
    }

    public FileScanVerdictSinkNotFoundException(string sinkName)
        : base($"The requested FileScan verdict sink '{sinkName}' is not configured.")
    {
        SinkName = sinkName;
    }

    public FileScanVerdictSinkNotFoundException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public string? SinkName { get; }
}
