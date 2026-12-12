namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class GrpcSettings
{
    public const string SectionName = nameof(Grpc);

    public const int DefaultHttpPort = 8080;

    public const int DefaultMaxSendMessageSizeBytes = 16 * 1024 * 1024;

    public const int MessageFramingHeadroomBytes = 64 * 1024;

    public bool Enabled { get; set; }

    public int? Port { get; set; }

    public int HttpPort { get; set; } = DefaultHttpPort;

    public int? MaxReceiveMessageSizeBytes { get; set; }

    public int MaxSendMessageSizeBytes { get; set; } = DefaultMaxSendMessageSizeBytes;

    public bool EnableDetailedErrors { get; set; }
}
