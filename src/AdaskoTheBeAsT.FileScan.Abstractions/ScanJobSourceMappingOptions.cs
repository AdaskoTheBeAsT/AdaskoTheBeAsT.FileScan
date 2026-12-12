using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Configures how raw messages received from an <see cref="AdaskoTheBeAsT.Messaging.Abstractions.IMessageSource"/>
/// are parsed into <see cref="Contracts.ScanJob"/> instances and mapped to allowlisted payload stores and verdict sinks.
/// </summary>
public sealed class ScanJobSourceMappingOptions
{
    public ScanJobMessageFormat MessageFormat { get; set; } = ScanJobMessageFormat.Auto;

    public string? DefaultStoreName { get; set; }

    public Dictionary<string, string> ContainerOrBucketStoreMappings { get; } =
        [with(StringComparer.OrdinalIgnoreCase)];

    public string? DefaultReplySinkName { get; set; }
}
