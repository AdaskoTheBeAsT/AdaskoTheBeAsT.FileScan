using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Parses raw broker message payloads into <see cref="ScanJob"/> instances across explicit ScanJob JSON
/// and cloud storage-event notifications (Azure Event Grid, AWS S3 / EventBridge, GCS Pub/Sub).
/// </summary>
public static class ScanJobPayloadParser
{
    public static bool TryParse(
        ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers,
        ScanJobSourceMappingOptions? options,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        var payload = body.IsEmpty ? string.Empty : Encoding.UTF8.GetString(body.Span);
        return TryParse(payload, headers, options, out job, out errorReason);
    }

    public static bool TryParse(
        string payload,
        IReadOnlyDictionary<string, string>? headers,
        ScanJobSourceMappingOptions? options,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        var effectiveOptions = options ?? new ScanJobSourceMappingOptions();
        var defaultStore = effectiveOptions.DefaultStoreName;
        var mappings = effectiveOptions.ContainerOrBucketStoreMappings;
        var defaultReplySink = effectiveOptions.DefaultReplySinkName;

        return effectiveOptions.MessageFormat switch
        {
            ScanJobMessageFormat.ScanJob => TryDeserializeScanJob(
                AwsS3EventNotificationParser.UnwrapSnsNotificationEnvelope(payload),
                defaultReplySink,
                out job,
                out errorReason),
            ScanJobMessageFormat.AzureEventGridBlobCreated => AzureBlobCreatedEventParser.TryParse(
                payload,
                defaultStore,
                mappings,
                defaultReplySink,
                out job,
                out errorReason),
            ScanJobMessageFormat.AwsS3EventNotification => AwsS3EventNotificationParser.TryParse(
                payload,
                defaultStore,
                mappings,
                defaultReplySink,
                out job,
                out errorReason),
            ScanJobMessageFormat.GcsNotification => GcsObjectFinalizeEventParser.TryParse(
                payload,
                headers,
                defaultStore,
                mappings,
                defaultReplySink,
                out job,
                out errorReason),
            _ => TryParseAuto(payload, headers, defaultStore, mappings, defaultReplySink, out job, out errorReason),
        };
    }

    private static bool TryParseAuto(
        string payload,
        IReadOnlyDictionary<string, string>? headers,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? mappings,
        string? defaultReplySinkName,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        var unwrapped = AwsS3EventNotificationParser.UnwrapSnsNotificationEnvelope(payload);
        if (!string.IsNullOrWhiteSpace(unwrapped)
            && TryDeserializeScanJob(unwrapped, defaultReplySinkName, out job, out _))
        {
            errorReason = null;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(unwrapped)
            && AzureBlobCreatedEventParser.TryParse(
                unwrapped,
                defaultStoreName,
                mappings,
                defaultReplySinkName,
                out job,
                out _))
        {
            errorReason = null;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(unwrapped)
            && AwsS3EventNotificationParser.TryParse(
                unwrapped,
                defaultStoreName,
                mappings,
                defaultReplySinkName,
                out job,
                out _))
        {
            errorReason = null;
            return true;
        }

        if (GcsObjectFinalizeEventParser.TryParse(
                unwrapped,
                headers,
                defaultStoreName,
                mappings,
                defaultReplySinkName,
                out job,
                out _))
        {
            errorReason = null;
            return true;
        }

        job = null;
        errorReason = string.IsNullOrWhiteSpace(payload)
            ? "Scan job message payload is empty."
            : "Message payload did not match ScanJob JSON or supported cloud storage event formats.";
        return false;
    }

    private static bool TryDeserializeScanJob(
        string payload,
        string? defaultReplySinkName,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (!ScanJobSerializer.TryDeserializeJob(payload, out job, out errorReason))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(job.JobId)
            || string.IsNullOrWhiteSpace(job.StoreName)
            || string.IsNullOrWhiteSpace(job.ObjectKey))
        {
            job = null;
            errorReason = "ScanJob payload is missing required JobId, StoreName, or ObjectKey.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(job.ReplySinkName)
            && !string.IsNullOrWhiteSpace(defaultReplySinkName))
        {
            job = job with
            {
                ReplySinkName = defaultReplySinkName.Trim(),
            };
        }

        errorReason = null;
        return true;
    }
}
