using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Configures source-to-store mapping overrides when adapting <see cref="AdaskoTheBeAsT.Messaging.Abstractions.IMessageSource"/>
/// instances into <see cref="IScanJobSource"/> instances.
/// </summary>
public sealed class FileScanMessagingBridgeOptions
{
    public const string SectionName = "FileScan:MessagingBridge";

    public ScanJobSourceMappingOptions DefaultSourceMapping { get; set; } = new();

    public Dictionary<string, ScanJobSourceMappingOptions> SourceMappings { get; } =
        [with(StringComparer.OrdinalIgnoreCase)];

    public ScanJobSourceMappingOptions ResolveMapping(string sourceName)
    {
        if (!string.IsNullOrWhiteSpace(sourceName)
            && SourceMappings.TryGetValue(sourceName.Trim(), out var configured))
        {
            return configured;
        }

        return DefaultSourceMapping;
    }
}
