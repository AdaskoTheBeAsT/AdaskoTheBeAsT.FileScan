namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class KestrelLimitsSettings
{
    public const string SectionName = "KestrelLimits";

    public bool AddServerHeader { get; set; }

    public int KeepAliveTimeoutSeconds { get; set; } = 60;

    public int RequestHeadersTimeoutSeconds { get; set; } = 30;

    public long MaxConcurrentConnections { get; set; } = 500;

    public long MaxConcurrentUpgradedConnections { get; set; }

    public long DefaultMaxRequestBodySize { get; set; } = 65_536;

    public int MaxRequestHeadersTotalSize { get; set; } = 32_768;

    public int MaxRequestHeaderCount { get; set; } = 100;
}
