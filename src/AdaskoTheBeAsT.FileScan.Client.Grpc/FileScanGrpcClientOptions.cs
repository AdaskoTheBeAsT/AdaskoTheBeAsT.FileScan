using System;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public sealed class FileScanGrpcClientOptions
{
    public const string SectionName = "FileScanGrpcClient";

    public string Address { get; set; } = string.Empty;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    public int ChunkSizeBytes { get; set; } = 128 * 1024;

    public int MaxUnaryRetryAttempts { get; set; } = 3;

    public TimeSpan InitialRetryBackoff { get; set; } = TimeSpan.FromMilliseconds(200);

    public FileScanGrpcClientAuthenticationOptions Authentication { get; set; } = new();
}
