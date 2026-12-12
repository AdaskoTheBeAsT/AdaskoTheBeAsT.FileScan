using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanTransientBrokerException : FileScanException
{
    public FileScanTransientBrokerException()
        : base("The FileScan messaging broker encountered a transient failure.")
    {
    }

    public FileScanTransientBrokerException(string message)
        : base(message)
    {
    }

    public FileScanTransientBrokerException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }

    public FileScanTransientBrokerException(
        string brokerName,
        string message,
        Exception? innerException = null)
        : base(message, innerException!)
    {
        BrokerName = brokerName;
    }

    public string? BrokerName { get; }
}
