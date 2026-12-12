using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Opt-in post-scan action writing FileScan verdict tags through any Layer 0 <see cref="IObjectTagStorage"/>
/// (Azure Blob Index Tags, S3 Object Tags, GCS custom metadata, etc.).
/// </summary>
public sealed class StorageObjectTagPostScanAction : IPostScanAction
{
    private readonly IObjectTagStorage _storage;
    private readonly string _storeName;
    private readonly string _verdictTagKey;
    private readonly string _engineVersionsTagKey;
    private readonly string _scannedAtTagKey;

    public StorageObjectTagPostScanAction(
        IObjectTagStorage storage,
        StorageObjectTagPostScanActionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (string.IsNullOrWhiteSpace(storage.StoreName))
        {
            throw new ArgumentException("Storage StoreName cannot be null or whitespace.", nameof(storage));
        }

        _storage = storage;
        _storeName = storage.StoreName.Trim();
        ActionName = string.IsNullOrWhiteSpace(options?.ActionName)
            ? $"storage-tags:{_storeName}"
            : options.ActionName.Trim();
        _verdictTagKey = string.IsNullOrWhiteSpace(options?.VerdictTagKey)
            ? BrokerHeaderNames.Verdict
            : options.VerdictTagKey.Trim();
        _engineVersionsTagKey = string.IsNullOrWhiteSpace(options?.EngineVersionsTagKey)
            ? BrokerHeaderNames.EngineVersions
            : options.EngineVersionsTagKey.Trim();
        _scannedAtTagKey = string.IsNullOrWhiteSpace(options?.ScannedAtTagKey)
            ? BrokerHeaderNames.ScannedAtUtc
            : options.ScannedAtTagKey.Trim();
    }

    public string ActionName { get; }

    public bool CanHandle(string storeName) =>
        string.Equals(storeName?.Trim(), _storeName, StringComparison.OrdinalIgnoreCase);

    public Task ExecuteAsync(
        ScanJob job,
        ScanJobResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(result);

        var normalizedKey = ObjectKeyValidator.ValidateAndNormalize(_storeName, job.ObjectKey);
        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [_verdictTagKey] = result.Verdict.ToString().ToLowerInvariant(),
            [_scannedAtTagKey] = result.CompletedAtUtc.UtcDateTime.ToString(
                "yyyy-MM-ddTHH:mm:ssZ",
                CultureInfo.InvariantCulture),
        };

        var engineVersions = SanitizeTagValue(result.GetEngineVersionsSummary());
        if (!string.IsNullOrEmpty(engineVersions))
        {
            tags[_engineVersionsTagKey] = engineVersions;
        }

        return _storage.SetTagsAsync(
            normalizedKey,
            tags,
            expectedVersion: result.ScannedVersion,
            cancellationToken: cancellationToken);
    }

    private static string SanitizeTagValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sanitized = value.Replace(',', ' ').Replace(';', ' ').Trim();
        return sanitized.Length <= 256 ? sanitized : sanitized[..256];
    }
}
