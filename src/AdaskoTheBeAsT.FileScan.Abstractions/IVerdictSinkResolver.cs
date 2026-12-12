using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public interface IVerdictSinkResolver
{
    IReadOnlyCollection<string> SinkNames { get; }

    bool TryGetSink(
        string? sinkName,
        [NotNullWhen(true)] out IVerdictSink? sink);

    IVerdictSink GetRequiredSink(string? sinkName = null);
}
