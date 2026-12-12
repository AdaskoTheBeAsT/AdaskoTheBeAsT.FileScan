using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Pure-JSON parser for Google Cloud Storage Pub/Sub <c>OBJECT_FINALIZE</c> notifications
/// delegating to Layer 0 <see cref="GcsObjectFinalizeStorageEventParser"/>.
/// </summary>
public static class GcsObjectFinalizeEventParser
{
    public static bool TryParse(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        string? defaultReplySinkName,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (!GcsObjectFinalizeStorageEventParser.TryParseEvent(
                payload,
                attributes,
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
}
