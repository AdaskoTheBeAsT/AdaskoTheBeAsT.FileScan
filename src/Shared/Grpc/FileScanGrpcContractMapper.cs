using System;
using System.Collections.Generic;
using System.Globalization;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.V1;

namespace AdaskoTheBeAsT.FileScan.Grpc.Internal;

internal static class FileScanGrpcContractMapper
{
    public static ScanOptions? ToProto(ScanEngineOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        var proto = new ScanOptions();
        if (options.TimeoutSeconds.HasValue)
        {
            proto.TimeoutSeconds = options.TimeoutSeconds.Value;
        }

        if (options.IncludeTags.HasValue)
        {
            proto.IncludeTags = options.IncludeTags.Value;
        }

        if (options.IncludeMetadata.HasValue)
        {
            proto.IncludeMetadata = options.IncludeMetadata.Value;
        }

        if (options.IncludePatterns.HasValue)
        {
            proto.IncludePatterns = options.IncludePatterns.Value;
        }

        if (options.FastScan.HasValue)
        {
            proto.FastScan = options.FastScan.Value;
        }

        if (options.MaxMatchesPerPattern.HasValue)
        {
            proto.MaxMatchesPerPattern = options.MaxMatchesPerPattern.Value;
        }

        if (options.EngineParameters is { Count: > 0 })
        {
            foreach (var pair in options.EngineParameters)
            {
                proto.EngineParameters[pair.Key] = pair.Value;
            }
        }

        return proto;
    }

    public static Grpc.V1.ScanReferenceRequest ToProto(Contracts.ScanReferenceRequest request)
    {
        var proto = new Grpc.V1.ScanReferenceRequest
        {
            StoreName = request.StoreName,
            ObjectKey = request.ObjectKey,
            Options = ToProto(request.Options),
        };
        if (!string.IsNullOrEmpty(request.ExpectedVersion))
        {
            proto.ExpectedVersion = request.ExpectedVersion;
        }

        if (request.ExpectedLength.HasValue)
        {
            proto.ExpectedLength = request.ExpectedLength.Value;
        }

        return proto;
    }

    public static Grpc.V1.ScanResponse ToProto(Contracts.ScanResponse response)
    {
        var proto = new Grpc.V1.ScanResponse
        {
            Verdict = (ScanVerdictProto)response.Verdict,
            ScannedBytes = response.ScannedBytes,
            DurationMilliseconds = response.DurationMilliseconds,
            FailureCode = (ScanFailureCodeProto)response.FailureCode,
        };
        if (!string.IsNullOrEmpty(response.ErrorMessage))
        {
            proto.ErrorMessage = response.ErrorMessage;
        }

        foreach (var engine in response.Engines)
        {
            proto.Engines.Add(ToEngineResultProto(engine));
        }

        return proto;
    }

    public static ScanReferenceResponse ToProto(ReferenceScanResult result)
    {
        var proto = new ScanReferenceResponse
        {
            StoreName = result.StoreName,
            ObjectKey = result.ObjectKey,
            ScannedBytes = result.ScannedBytes,
            Verdict = (ScanVerdictProto)result.Verdict,
            FailureCode = (ScanFailureCodeProto)result.FailureCode,
            CompletedAtUtc = result.CompletedAtUtc.ToString("O", CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(result.ScannedVersion))
        {
            proto.ScannedVersion = result.ScannedVersion;
        }

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            proto.ErrorMessage = result.ErrorMessage;
        }

        foreach (var engine in result.Engines)
        {
            proto.Engines.Add(ToEngineResultProto(engine));
        }

        return proto;
    }

    public static Grpc.V1.EnginesStatusResponse ToProto(Contracts.EnginesStatusResponse status)
    {
        var proto = new Grpc.V1.EnginesStatusResponse
        {
            CheckedAtUtc = status.CheckedAtUtc.ToString("O", CultureInfo.InvariantCulture),
        };
        foreach (var engine in status.Engines)
        {
            var entry = new ScanEngineHealthProto
            {
                EngineName = engine.EngineName,
                IsHealthy = engine.IsHealthy,
            };
            if (!string.IsNullOrEmpty(engine.EngineVersion))
            {
                entry.EngineVersion = engine.EngineVersion;
            }

            if (!string.IsNullOrEmpty(engine.RulesOrDatabaseVersion))
            {
                entry.RulesOrDatabaseVersion = engine.RulesOrDatabaseVersion;
            }

            if (!string.IsNullOrEmpty(engine.Description))
            {
                entry.Description = engine.Description;
            }

            if (engine.CheckedAtUtc.HasValue)
            {
                entry.CheckedAtUtc = engine.CheckedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture);
            }

            proto.Engines.Add(entry);
        }

        return proto;
    }

    public static ScanEngineOptions? FromProto(ScanOptions? proto)
    {
        if (proto is null)
        {
            return null;
        }

        Dictionary<string, string>? parameters = null;
        if (proto.EngineParameters.Count > 0)
        {
            parameters = new Dictionary<string, string>(proto.EngineParameters.Count, StringComparer.Ordinal);
            foreach (var pair in proto.EngineParameters)
            {
                parameters[pair.Key] = pair.Value;
            }
        }

        return new ScanEngineOptions
        {
            TimeoutSeconds = proto.HasTimeoutSeconds ? proto.TimeoutSeconds : null,
            IncludeTags = proto.HasIncludeTags ? proto.IncludeTags : null,
            IncludeMetadata = proto.HasIncludeMetadata ? proto.IncludeMetadata : null,
            IncludePatterns = proto.HasIncludePatterns ? proto.IncludePatterns : null,
            FastScan = proto.HasFastScan ? proto.FastScan : null,
            MaxMatchesPerPattern = proto.HasMaxMatchesPerPattern ? proto.MaxMatchesPerPattern : null,
            EngineParameters = parameters,
        };
    }

    public static Contracts.ScanReferenceRequest FromProto(Grpc.V1.ScanReferenceRequest proto) =>
        new()
        {
            StoreName = proto.StoreName,
            ObjectKey = proto.ObjectKey,
            ExpectedVersion = proto.HasExpectedVersion ? proto.ExpectedVersion : null,
            ExpectedLength = proto.HasExpectedLength ? proto.ExpectedLength : null,
            Options = FromProto(proto.Options),
        };

    public static Contracts.ScanResponse FromProto(Grpc.V1.ScanResponse proto)
    {
        var engines = new ScanEngineResult[proto.Engines.Count];
        for (var i = 0; i < proto.Engines.Count; i++)
        {
            engines[i] = FromEngineResultProto(proto.Engines[i]);
        }

        return new Contracts.ScanResponse
        {
            Verdict = (ScanVerdict)proto.Verdict,
            ScannedBytes = proto.ScannedBytes,
            DurationMilliseconds = proto.DurationMilliseconds,
            Engines = engines,
            FailureCode = (ScanFailureCode)proto.FailureCode,
            ErrorMessage = proto.HasErrorMessage ? proto.ErrorMessage : null,
        };
    }

    public static ReferenceScanResult FromProto(ScanReferenceResponse proto)
    {
        var engines = new ScanEngineResult[proto.Engines.Count];
        for (var i = 0; i < proto.Engines.Count; i++)
        {
            engines[i] = FromEngineResultProto(proto.Engines[i]);
        }

        var completedAt = ParseTimestampOrUtcNow(proto.CompletedAtUtc);

        return new ReferenceScanResult
        {
            StoreName = proto.StoreName,
            ObjectKey = proto.ObjectKey,
            ScannedVersion = proto.HasScannedVersion ? proto.ScannedVersion : null,
            ScannedBytes = proto.ScannedBytes,
            Verdict = (ScanVerdict)proto.Verdict,
            Engines = engines,
            FailureCode = (ScanFailureCode)proto.FailureCode,
            ErrorMessage = proto.HasErrorMessage ? proto.ErrorMessage : null,
            CompletedAtUtc = completedAt,
        };
    }

    public static Contracts.EnginesStatusResponse FromProto(Grpc.V1.EnginesStatusResponse proto)
    {
        var engines = new ScanEngineHealth[proto.Engines.Count];
        for (var i = 0; i < proto.Engines.Count; i++)
        {
            var item = proto.Engines[i];
            DateTimeOffset? checkedAt = null;
            if (item.HasCheckedAtUtc
                && DateTimeOffset.TryParse(
                    item.CheckedAtUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var itemParsed))
            {
                checkedAt = itemParsed;
            }

            engines[i] = new ScanEngineHealth(
                EngineName: item.EngineName,
                IsHealthy: item.IsHealthy,
                EngineVersion: item.HasEngineVersion ? item.EngineVersion : null,
                RulesOrDatabaseVersion: item.HasRulesOrDatabaseVersion ? item.RulesOrDatabaseVersion : null,
                Description: item.HasDescription ? item.Description : null,
                CheckedAtUtc: checkedAt);
        }

        return new Contracts.EnginesStatusResponse
        {
            Engines = engines,
            CheckedAtUtc = ParseTimestampOrUtcNow(proto.CheckedAtUtc),
        };
    }

    private static DateTimeOffset ParseTimestampOrUtcNow(string value)
    {
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.UtcNow;
    }

    private static ScanEngineResultProto ToEngineResultProto(ScanEngineResult result)
    {
        var proto = new ScanEngineResultProto
        {
            EngineName = result.EngineName,
            Verdict = (ScanVerdictProto)result.Verdict,
            ScannedBytes = result.ScannedBytes,
            FailureCode = (ScanFailureCodeProto)result.FailureCode,
            DurationMilliseconds = result.Duration.TotalMilliseconds,
        };
        if (!string.IsNullOrEmpty(result.EngineVersion))
        {
            proto.EngineVersion = result.EngineVersion;
        }

        if (!string.IsNullOrEmpty(result.RulesOrDatabaseVersion))
        {
            proto.RulesOrDatabaseVersion = result.RulesOrDatabaseVersion;
        }

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            proto.ErrorMessage = result.ErrorMessage;
        }

        foreach (var finding in result.Findings)
        {
            var fp = new ScanFindingProto
            {
                EngineName = finding.EngineName,
                Identifier = finding.Identifier,
            };
            if (!string.IsNullOrEmpty(finding.Namespace))
            {
                fp.Namespace = finding.Namespace;
            }

            if (finding.Tags is { Count: > 0 })
            {
                fp.Tags.AddRange(finding.Tags);
            }

            if (finding.Metadata is { Count: > 0 })
            {
                foreach (var pair in finding.Metadata)
                {
                    fp.Metadata[pair.Key] = pair.Value;
                }
            }

            proto.Findings.Add(fp);
        }

        return proto;
    }

    private static ScanEngineResult FromEngineResultProto(ScanEngineResultProto proto)
    {
        var findings = new ScanFinding[proto.Findings.Count];
        for (var i = 0; i < proto.Findings.Count; i++)
        {
            var fp = proto.Findings[i];
            Dictionary<string, string>? metadata = null;
            if (fp.Metadata.Count > 0)
            {
                metadata = new Dictionary<string, string>(fp.Metadata.Count, StringComparer.Ordinal);
                foreach (var pair in fp.Metadata)
                {
                    metadata[pair.Key] = pair.Value;
                }
            }

            findings[i] = new ScanFinding(
                EngineName: fp.EngineName,
                Identifier: fp.Identifier,
                Namespace: fp.HasNamespace ? fp.Namespace : null,
                Tags: fp.Tags.Count > 0 ? [.. fp.Tags] : null,
                Metadata: metadata);
        }

        return new ScanEngineResult(
            EngineName: proto.EngineName,
            Verdict: (ScanVerdict)proto.Verdict,
            ScannedBytes: proto.ScannedBytes,
            EngineVersion: proto.HasEngineVersion ? proto.EngineVersion : null,
            RulesOrDatabaseVersion: proto.HasRulesOrDatabaseVersion ? proto.RulesOrDatabaseVersion : null,
            Findings: findings,
            FailureCode: (ScanFailureCode)proto.FailureCode,
            Duration: TimeSpan.FromMilliseconds(proto.DurationMilliseconds),
            ErrorMessage: proto.HasErrorMessage ? proto.ErrorMessage : null);
    }
}
