using System.Collections.Generic;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Shared fail-closed verdict precedence helpers: <see cref="ScanVerdict.Infected"/> &gt;
/// <see cref="ScanVerdict.Incomplete"/> &gt; <see cref="ScanVerdict.Failed"/> &gt; <see cref="ScanVerdict.Clean"/>.
/// </summary>
public static class ScanVerdictPrecedence
{
    public static int Rank(ScanVerdict verdict) =>
        verdict switch
        {
            ScanVerdict.Clean => 0,
            ScanVerdict.Failed => 1,
            ScanVerdict.Incomplete => 2,
            ScanVerdict.Infected => 3,
            _ => 1,
        };

    public static ScanVerdict Combine(
        ScanVerdict left,
        ScanVerdict right) =>
        Rank(right) > Rank(left) ? right : left;

    public static IReadOnlyList<ScanEngineResult> FlattenResults(ScanEngineResult result)
    {
        if (result.SubResults is null or { Count: 0 })
        {
            return [result];
        }

        var flattened = new List<ScanEngineResult>(result.SubResults.Count);
        foreach (var child in result.SubResults)
        {
            if (child.SubResults is { Count: > 0 })
            {
                flattened.AddRange(FlattenResults(child));
            }
            else
            {
                flattened.Add(child);
            }
        }

        return flattened;
    }
}
