namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed record PayloadMetadata(
    long Length,
    string? Version = null,
    string? ContentSha256 = null);
