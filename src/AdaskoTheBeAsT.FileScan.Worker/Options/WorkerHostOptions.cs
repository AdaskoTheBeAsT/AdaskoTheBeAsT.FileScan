using System;

namespace AdaskoTheBeAsT.FileScan.Worker.Options;

public sealed class WorkerHostOptions
{
    public const string SectionName = "FileScanWorkerHost";

    public bool RequireJobSourcesForReadiness { get; set; }

    public int UnhealthyBrokerFailureThreshold { get; set; } = 5;

    public TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan InitialErrorBackoff { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxErrorBackoff { get; set; } = TimeSpan.FromSeconds(30);

    public long MinFreeSpoolBytesToReceive { get; set; }
}
