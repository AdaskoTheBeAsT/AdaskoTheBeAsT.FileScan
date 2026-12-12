namespace AdaskoTheBeAsT.FileScan.Abstractions;

public static class BrokerHeaderNames
{
    public const string TraceParent = "traceparent";

    public const string TraceState = "tracestate";

    public const string Verdict = "filescan-verdict";

    public const string StoreName = "filescan-store";

    public const string JobId = "filescan-job-id";

    public const string CorrelationId = "filescan-correlation-id";

    public const string EngineVersions = "filescan-engines";

    public const string ScannedAtUtc = "filescan-scanned-at";

    public const string DeadLetterReason = "filescan-deadletter-reason";

    public const string DeadLetterDescription = "filescan-deadletter-description";
}
