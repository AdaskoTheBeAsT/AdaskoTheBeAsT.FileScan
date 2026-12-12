namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed record VerdictPublishContext(
    string? TraceParent = null,
    string? TraceState = null);
