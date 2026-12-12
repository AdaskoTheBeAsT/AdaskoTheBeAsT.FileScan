using System;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class FileScanWebApiOptions
{
    public const string SectionName = "FileScanWebApi";

    public long MaxFileBytes { get; set; } = 64L * 1024 * 1024;

    public int MaxInMemoryScanBytes { get; set; } = 4 * 1024 * 1024;

    public int MaxJsonScanBytes { get; set; } = 2 * 1024 * 1024;

    public int DefaultRequestTimeoutSeconds { get; set; } = 30;

    public int MaxAllowedTimeoutSeconds { get; set; } = 300;

    public int MaxAllowedMatchesPerPattern { get; set; } = 10_000;

    public long EffectiveMaxJsonScanBytes => Math.Min(Math.Min(MaxJsonScanBytes, MaxInMemoryScanBytes), MaxFileBytes);
}
