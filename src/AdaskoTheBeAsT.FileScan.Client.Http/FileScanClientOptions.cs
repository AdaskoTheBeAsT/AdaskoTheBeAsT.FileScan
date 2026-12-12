using System;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public sealed class FileScanClientOptions
{
    public const string SectionName = "FileScanClient";

    public string Url { get; set; } = string.Empty;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan PooledConnectionLifetime { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan PooledConnectionIdleTimeout { get; set; } = TimeSpan.FromMinutes(1);

    public long MaxRetryableContentBytes { get; set; } = 1024 * 1024;

    public FileScanClientAuthenticationOptions Authentication { get; set; } = new();
}
