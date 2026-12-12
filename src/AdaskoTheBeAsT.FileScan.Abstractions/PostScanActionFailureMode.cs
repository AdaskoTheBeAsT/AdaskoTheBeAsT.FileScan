namespace AdaskoTheBeAsT.FileScan.Abstractions;

public enum PostScanActionFailureMode
{
    /// <summary>Log a warning and continue delivering the scan verdict (default).</summary>
    LogWarning = 0,

    /// <summary>Treat post-scan action errors as transient faults so the job is abandoned and retried.</summary>
    TransientRetry = 1,
}
