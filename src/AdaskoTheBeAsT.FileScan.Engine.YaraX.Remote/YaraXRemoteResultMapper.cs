using System;
using System.Collections.Generic;
using System.Globalization;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.YaraX.Contracts;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;

internal static class YaraXRemoteResultMapper
{
    public static YaraXScanOptions ToYaraXOptions(
        ScanEngineOptions? requestOptions,
        YaraXRemoteEngineOptions engineOptions) =>
        new()
        {
            IncludeTags = requestOptions?.IncludeTags ?? engineOptions.IncludeTags,
            IncludeMetadata = requestOptions?.IncludeMetadata ?? engineOptions.IncludeMetadata,
            IncludePatterns = requestOptions?.IncludePatterns ?? engineOptions.IncludePatterns,
            FastScan = requestOptions?.FastScan ?? engineOptions.FastScan,
            TimeoutSeconds = requestOptions?.TimeoutSeconds ?? engineOptions.DefaultTimeoutSeconds,
            MaxMatchesPerPattern = requestOptions?.MaxMatchesPerPattern ?? engineOptions.MaxMatchesPerPattern,
        };

    public static ScanEngineResult ToScanEngineResult(
        string engineName,
        YaraXScanResult result,
        string? rulesVersion,
        TimeSpan duration)
    {
        var findings = MapFindings(engineName, result.Matches);
        var verdict = findings.Count > 0 ? ScanVerdict.Infected : ScanVerdict.Clean;

        return new ScanEngineResult(
            EngineName: engineName,
            Verdict: verdict,
            ScannedBytes: result.ScannedBytes,
            EngineVersion: "yara-x-remote",
            RulesOrDatabaseVersion: rulesVersion,
            Findings: findings,
            FailureCode: ScanFailureCode.None,
            Duration: duration);
    }

    private static IReadOnlyList<ScanFinding> MapFindings(
        string engineName,
        IReadOnlyList<YaraXRuleMatch> matches)
    {
        if (matches.Count == 0)
        {
            return [];
        }

        var findings = new ScanFinding[matches.Count];
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            findings[i] = new ScanFinding(
                EngineName: engineName,
                Identifier: match.Identifier,
                Namespace: string.IsNullOrWhiteSpace(match.Namespace) ? null : match.Namespace,
                Tags: match.Tags.Count > 0 ? match.Tags : null,
                Metadata: MapMetadata(match.Metadata));
        }

        return findings;
    }

    private static Dictionary<string, string>? MapMetadata(IReadOnlyList<YaraXMetadataEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var dict = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Identifier))
            {
                continue;
            }

            dict[entry.Identifier] = FormatMetadataValue(entry);
        }

        return dict.Count > 0 ? dict : null;
    }

    private static string FormatMetadataValue(YaraXMetadataEntry entry) =>
        entry.ValueType switch
        {
            YaraXMetadataType.Integer when entry.IntegerValue.HasValue =>
                entry.IntegerValue.Value.ToString(CultureInfo.InvariantCulture),
            YaraXMetadataType.Float when entry.FloatValue.HasValue =>
                entry.FloatValue.Value.ToString("R", CultureInfo.InvariantCulture),
            YaraXMetadataType.Boolean when entry.BooleanValue.HasValue =>
                entry.BooleanValue.Value ? "true" : "false",
            YaraXMetadataType.String => entry.StringValue ?? string.Empty,
            YaraXMetadataType.Bytes when entry.BytesValue is not null =>
                Convert.ToHexString(entry.BytesValue),
            _ => entry.StringValue ?? string.Empty,
        };
}
