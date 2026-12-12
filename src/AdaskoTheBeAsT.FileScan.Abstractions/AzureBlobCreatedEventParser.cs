using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Pure-JSON parser for Azure Event Grid <c>Microsoft.Storage.BlobCreated</c> notifications
/// delegating to Layer 0 <see cref="AzureBlobCreatedStorageEventParser"/>.
/// </summary>
public static class AzureBlobCreatedEventParser
{
    public static bool TryParse(
        string payload,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerStoreMappings,
        string? defaultReplySinkName,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (!AzureBlobCreatedStorageEventParser.TryParse(
                payload,
                defaultStoreName,
                containerStoreMappings,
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
