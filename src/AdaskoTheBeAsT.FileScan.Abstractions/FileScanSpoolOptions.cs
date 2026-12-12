using System;
using System.IO;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class FileScanSpoolOptions
{
    public const string SectionName = "FileScanSpool";

    public const int DefaultMaxInMemoryScanBytes = 4 * 1024 * 1024;

    public const long DefaultSpoolBudgetBytes = 512L * 1024 * 1024;

    public const int DefaultMaxConcurrentSpools = 32;

    public string TempDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "AdaskoTheBeAsT.FileScan");

    public int MaxInMemoryScanBytes { get; set; } = DefaultMaxInMemoryScanBytes;

    public long SpoolBudgetBytes { get; set; } = DefaultSpoolBudgetBytes;

    public int MaxConcurrentSpools { get; set; } = DefaultMaxConcurrentSpools;

    public bool CleanupAbandonedSpoolFilesOnStartup { get; set; } = true;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TempDirectory))
        {
            throw new InvalidOperationException("FileScanSpool TempDirectory cannot be empty.");
        }

        if (MaxInMemoryScanBytes <= 0)
        {
            throw new InvalidOperationException("FileScanSpool MaxInMemoryScanBytes must be positive.");
        }

        if (SpoolBudgetBytes <= 0)
        {
            throw new InvalidOperationException("FileScanSpool SpoolBudgetBytes must be positive.");
        }

        if (MaxConcurrentSpools <= 0)
        {
            throw new InvalidOperationException("FileScanSpool MaxConcurrentSpools must be positive.");
        }
    }
}
