using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class ReferenceScannerService(
    IPayloadStoreResolver storeResolver,
    IScanEngine scanEngine,
    TimeProvider? timeProvider = null)
    : IReferenceScannerService
{
    private readonly IPayloadStoreResolver _storeResolver =
        storeResolver ?? throw new ArgumentNullException(nameof(storeResolver));

    private readonly IScanEngine _scanEngine =
        scanEngine ?? throw new ArgumentNullException(nameof(scanEngine));

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<ReferenceScanResult> ScanReferenceAsync(
        ScanReferenceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.StoreName))
        {
            throw new FileScanStoreNotFoundException(string.Empty);
        }

        if (string.IsNullOrWhiteSpace(request.ObjectKey))
        {
            throw new FileScanInvalidObjectKeyException(
                request.StoreName.Trim(),
                request.ObjectKey ?? string.Empty,
                "ObjectKey cannot be empty.");
        }

        ValidateOptions(request.Options);
        var maxFileBytes = _scanEngine.MaximumFileBytes;
        ValidateDeclaredExpectedLength(request.ExpectedLength, maxFileBytes);

        var store = _storeResolver.GetRequiredStore(request.StoreName);
        var metadata = await store.GetMetadataAsync(request.ObjectKey, cancellationToken).ConfigureAwait(false);
        ValidateMetadataAgainstRequest(store.StoreName, request, metadata, maxFileBytes);

        var (engineResult, effectiveMetadata) = await ExecuteStoreScanAsync(
                store,
                request,
                metadata,
                maxFileBytes,
                cancellationToken)
            .ConfigureAwait(false);

        if (engineResult.Verdict == ScanVerdict.Clean)
        {
            VerifyScannedLength(engineResult.ScannedBytes, effectiveMetadata.Length, request.ExpectedLength);
        }

        var flattenedEngines = ScanVerdictPrecedence.FlattenResults(engineResult);
        return new ReferenceScanResult
        {
            StoreName = store.StoreName,
            ObjectKey = request.ObjectKey,
            ScannedVersion = effectiveMetadata.Version,
            ScannedBytes = engineResult.ScannedBytes,
            Verdict = engineResult.Verdict,
            Engines = flattenedEngines,
            FailureCode = engineResult.FailureCode,
            ErrorMessage = engineResult.ErrorMessage,
            CompletedAtUtc = _timeProvider.GetUtcNow(),
        };
    }

    private static void ValidateOptions(ScanEngineOptions? options)
    {
        if (options is null)
        {
            return;
        }

        if (options.TimeoutSeconds is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "TimeoutSeconds must be positive when specified.");
        }

        if (options.MaxMatchesPerPattern is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaxMatchesPerPattern must be positive when specified.");
        }
    }

    private static void ValidateDeclaredExpectedLength(
        long? expectedLength,
        long maxFileBytes)
    {
        if (!expectedLength.HasValue)
        {
            return;
        }

        if (expectedLength.Value < 0)
        {
            throw new InvalidDataException("ExpectedLength cannot be negative.");
        }

        if (expectedLength.Value > maxFileBytes)
        {
            throw new FileScanPayloadTooLargeException(maxFileBytes, expectedLength.Value);
        }
    }

    private static void ValidateMetadataAgainstRequest(
        string storeName,
        ScanReferenceRequest request,
        PayloadMetadata metadata,
        long maxFileBytes)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (metadata.Length < 0)
        {
            throw new InvalidDataException("Payload store reported a negative object length.");
        }

        if (!string.IsNullOrEmpty(request.ExpectedVersion)
            && !string.Equals(metadata.Version, request.ExpectedVersion, StringComparison.Ordinal))
        {
            throw new FileScanPayloadVersionMismatchException(
                storeName,
                request.ObjectKey,
                request.ExpectedVersion,
                metadata.Version);
        }

        if (request.ExpectedLength.HasValue
            && metadata.Length != request.ExpectedLength.Value)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Payload length {metadata.Length} bytes did not match expected length {request.ExpectedLength.Value} bytes."));
        }

        if (metadata.Length > maxFileBytes)
        {
            throw new FileScanPayloadTooLargeException(maxFileBytes, metadata.Length);
        }
    }

    private static void VerifyScannedLength(
        long scannedBytes,
        long metadataLength,
        long? expectedLength)
    {
        if (scannedBytes != metadataLength
            || (expectedLength.HasValue && scannedBytes != expectedLength.Value))
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Engine scanned {scannedBytes} bytes, which did not match payload length {metadataLength} bytes."));
        }
    }

    private async Task<(ScanEngineResult Result, PayloadMetadata Metadata)> ExecuteStoreScanAsync(
        IPayloadStore store,
        ScanReferenceRequest request,
        PayloadMetadata initialMetadata,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        if (store.ReadMode == PayloadReadMode.DirectLocalFilePath
            && _scanEngine.SupportsTrustedLocalFilePath
            && store.TryResolveTrustedLocalPath(request.ObjectKey, out var trustedLocalPath))
        {
            var localResult = await _scanEngine
                .ScanLocalFileAsync(trustedLocalPath, initialMetadata.Length, request.Options, cancellationToken)
                .ConfigureAwait(false);

            // Re-check object metadata after direct local scanning when version pinning is requested
            // to guard against concurrent mutation on the local volume (TOCTOU).
            if (!string.IsNullOrEmpty(request.ExpectedVersion))
            {
                var postMetadata = await store.GetMetadataAsync(request.ObjectKey, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(postMetadata.Version, request.ExpectedVersion, StringComparison.Ordinal))
                {
                    throw new FileScanPayloadVersionMismatchException(
                        store.StoreName,
                        request.ObjectKey,
                        request.ExpectedVersion,
                        postMetadata.Version);
                }
            }

            return (localResult, initialMetadata);
        }

        var (stream, openedMetadata) = await store
            .OpenReadAsync(request.ObjectKey, request.ExpectedVersion, cancellationToken)
            .ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            ValidateMetadataAgainstRequest(store.StoreName, request, openedMetadata, maxFileBytes);
            var streamResult = await _scanEngine
                .ScanStreamAsync(stream, openedMetadata.Length, request.Options, cancellationToken)
                .ConfigureAwait(false);
            return (streamResult, openedMetadata);
        }
    }
}
