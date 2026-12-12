namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Tracks available local temp spool disk budget and active concurrent spool files for backpressure gating.
/// </summary>
public interface ISpoolCapacityMonitor
{
    long SpoolBudgetBytes { get; }

    long AvailableSpoolBytes { get; }

    int ActiveSpools { get; }

    int MaxConcurrentSpools { get; }

    bool HasCapacity(long requiredBytes);
}
