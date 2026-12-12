using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.Worker.Options;

/// <summary>
/// Runtime selection of compiled-in scan engines for the worker host.
/// When <see cref="Enabled"/> is empty, defaults automatically to all compiled-in standalone engines
/// (preferring in-process <c>yarax</c> over <c>yarax-remote</c> when both are compiled in).
/// </summary>
public sealed class ScanEnginesHostOptions
{
    public const string SectionName = "FileScanEngines";

    public IList<string> Enabled { get; init; } = [];
}
