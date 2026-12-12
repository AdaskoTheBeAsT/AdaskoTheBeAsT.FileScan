using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class ScanEnginesHostOptions
{
    public const string SectionName = "FileScanEngines";

    public IList<string> Enabled { get; set; } = [];
}
