namespace AdaskoTheBeAsT.FileScan.Engine.YaraX;

/// <summary>
/// Configuration options for <see cref="YaraXScanEngine"/>.
/// </summary>
public sealed class YaraXEngineOptions
{
    public const string DefaultSectionName = "FileScan:Engines:YaraX";

    public const string DefaultEngineName = "yarax";

    public string EngineName { get; set; } = DefaultEngineName;

    public bool IncludeTags { get; set; } = true;

    public bool IncludeMetadata { get; set; } = true;

    public bool IncludePatterns { get; set; }

    public bool? FastScan { get; set; }

    public int? DefaultTimeoutSeconds { get; set; }

    public int? MaxMatchesPerPattern { get; set; }
}
