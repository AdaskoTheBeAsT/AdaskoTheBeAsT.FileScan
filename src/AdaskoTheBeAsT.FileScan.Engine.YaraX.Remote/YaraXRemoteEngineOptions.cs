using System;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;

/// <summary>
/// Configuration options for <see cref="YaraXRemoteScanEngine"/>.
/// </summary>
public sealed class YaraXRemoteEngineOptions
{
    public const string DefaultSectionName = "FileScan:Engines:YaraXRemote";

    public const string DefaultEngineName = "yarax-remote";

    public const long DefaultMaximumFileBytes = 100L * 1024 * 1024;

    public string EngineName { get; set; } = DefaultEngineName;

    public YaraXRemoteTransport Transport { get; set; } = YaraXRemoteTransport.Grpc;

    public long MaximumFileBytes { get; set; } = DefaultMaximumFileBytes;

    public bool IncludeVersionInResults { get; set; } = true;

    public TimeSpan VersionCacheDuration { get; set; } = TimeSpan.FromMinutes(5);

    public bool IncludeTags { get; set; } = true;

    public bool IncludeMetadata { get; set; } = true;

    public bool IncludePatterns { get; set; }

    public bool? FastScan { get; set; }

    public int? DefaultTimeoutSeconds { get; set; }

    public int? MaxMatchesPerPattern { get; set; }
}
