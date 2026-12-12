namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Controls how incoming broker message payloads are parsed into <see cref="Contracts.ScanJob"/> instances.
/// </summary>
public enum ScanJobMessageFormat
{
    Auto = 0,
    ScanJob = 1,
    AzureEventGridBlobCreated = 2,
    AwsS3EventNotification = 3,
    GcsNotification = 4,
}
