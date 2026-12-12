using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class WorkerPipelineOptions
{
    public const string SectionName = "FileScanWorker";

    public int MaxDeliveryCount { get; set; } = 5;

    public TimeSpan BaseAbandonDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxAbandonDelay { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan MaxProcessingDuration { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan DefaultLockRenewInterval { get; set; } = TimeSpan.FromSeconds(20);

    public string? DefaultVerdictSinkName { get; set; }

    public PostScanActionFailureMode PostScanActionFailureMode { get; set; } =
        PostScanActionFailureMode.LogWarning;

    public int? MaxConcurrency { get; set; }

    public int ReceiveBatchSize { get; set; } = 4;

    public TimeSpan ReceiveWaitTime { get; set; } = TimeSpan.FromSeconds(20);

    public TimeSpan IdleBackoffDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan CapacityBackoffDelay { get; set; } = TimeSpan.FromMilliseconds(500);
}
