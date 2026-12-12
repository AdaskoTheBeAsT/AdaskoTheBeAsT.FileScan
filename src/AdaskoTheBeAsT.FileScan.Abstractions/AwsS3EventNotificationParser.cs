using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Pure-JSON parser for Amazon S3 Event Notifications and EventBridge S3 <c>Object Created</c> events
/// delegating to Layer 0 <see cref="AwsS3StorageEventParser"/>.
/// </summary>
public static class AwsS3EventNotificationParser
{
    public static string UnwrapSnsNotificationEnvelope(string payload) =>
        AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope(payload);

    public static bool TryParse(
        string payload,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        string? defaultReplySinkName,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (!AwsS3StorageEventParser.TryParse(
                payload,
                defaultStoreName,
                bucketStoreMappings,
                out var storageEvent,
                out errorReason))
        {
            job = null;
            return false;
        }

        job = new ScanJob
        {
            JobId = !string.IsNullOrWhiteSpace(storageEvent.EventId)
                ? storageEvent.EventId
                : Guid.NewGuid().ToString("N"),
            CorrelationId = storageEvent.EventId,
            StoreName = storageEvent.StoreName,
            ObjectKey = storageEvent.ObjectKey,
            ExpectedVersion = storageEvent.VersionId,
            ExpectedLength = storageEvent.ContentLength,
            ReplySinkName = defaultReplySinkName,
        };
        return true;
    }

    internal static string DecodeS3ObjectKey(string rawKey) => AwsS3StorageEventParser.DecodeS3ObjectKey(rawKey);
}
