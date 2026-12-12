namespace AdaskoTheBeAsT.FileScan.Abstractions;

public enum JobProcessingOutcome
{
    CompletedClean = 0,
    CompletedInfected = 1,
    CompletedIncomplete = 2,
    CompletedFailed = 3,
    AbandonedForRetry = 4,
    DeadLettered = 5,
}
