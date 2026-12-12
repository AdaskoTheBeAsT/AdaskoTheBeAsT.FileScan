using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.Internal;
using AdaskoTheBeAsT.FileScan.Grpc.V1;
using AdaskoTheBeAsT.FileScan.WebApi.Endpoints;
using AdaskoTheBeAsT.FileScan.WebApi.Hosting;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.WebApi.Grpc;

internal sealed class FileScanGrpcScannerService(
    IScanEngine scanEngine,
    IReferenceScannerService referenceScannerService,
    IEnumerable<ScanEngineRegistration> registrations,
    IServiceProvider serviceProvider,
    IOptions<FileScanWebApiOptions> configOptions,
    TimeProvider? timeProvider = null)
    : AdaskoTheBeAsT.FileScan.Grpc.V1.FileScanScanner.FileScanScannerBase
{
    private const long PipePauseWriterThreshold = 512 * 1024;
    private const long PipeResumeWriterThreshold = 256 * 1024;

    private readonly IScanEngine _scanEngine =
        scanEngine ?? throw new ArgumentNullException(nameof(scanEngine));

    private readonly IReferenceScannerService _referenceScannerService =
        referenceScannerService ?? throw new ArgumentNullException(nameof(referenceScannerService));

    private readonly IEnumerable<ScanEngineRegistration> _registrations =
        registrations ?? throw new ArgumentNullException(nameof(registrations));

    private readonly IServiceProvider _serviceProvider =
        serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

    private readonly FileScanWebApiOptions _config =
        (configOptions ?? throw new ArgumentNullException(nameof(configOptions))).Value;

    public override async Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse> ScanBytes(
        AdaskoTheBeAsT.FileScan.Grpc.V1.ScanBytesRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var maxBytes = Math.Min(
            Math.Min(_config.MaxInMemoryScanBytes, _config.MaxFileBytes),
            _scanEngine.MaximumFileBytes);
        if (request.Data.Length > maxBytes)
        {
            throw new FileScanPayloadTooLargeException(maxBytes, request.Data.Length);
        }

        var options = FileScanGrpcContractMapper.FromProto(request.Options);
        ValidateOptionsOrThrow(options);

        var bytes = request.Data.ToByteArray();
        var memoryStream = new MemoryStream(bytes, writable: false);
        await using var streamLease = memoryStream.ConfigureAwait(false);
        var engineResult = await _scanEngine
            .ScanStreamAsync(memoryStream, bytes.LongLength, options, context.CancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.ToProto(FileScanScanResponseFactory.ToScanResponse(engineResult));
    }

    public override async Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse> ScanStream(
        IAsyncStreamReader<ScanStreamRequest> requestStream,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);

        var cancellationToken = context.CancellationToken;
        var effectiveMaxFileBytes = Math.Min(_config.MaxFileBytes, _scanEngine.MaximumFileBytes);
        var (expectedLength, options) = await ReadAndValidateHeaderAsync(
                requestStream,
                effectiveMaxFileBytes,
                cancellationToken)
            .ConfigureAwait(false);

        var pipe = new Pipe(
            new PipeOptions(
                pauseWriterThreshold: PipePauseWriterThreshold,
                resumeWriterThreshold: PipeResumeWriterThreshold,
                useSynchronizationContext: false));

        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pumpTask = PumpChunksToPipeAsync(
            requestStream,
            pipe.Writer,
            expectedLength,
            effectiveMaxFileBytes,
            pumpCts.Token);

        ScanEngineResult engineResult;
        var readerStream = pipe.Reader.AsStream(leaveOpen: false);
        try
        {
            await using (readerStream.ConfigureAwait(false))
            {
                engineResult = await _scanEngine
                    .ScanStreamAsync(readerStream, expectedLength, options, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            await pumpCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (Exception pumpEx) when (pumpEx is FileScanPayloadTooLargeException or InvalidDataException)
            {
                throw;
            }
            catch (Exception) when (pumpCts.IsCancellationRequested)
            {
                _ = pumpTask.Status;
            }

            throw;
        }

        await pumpTask.ConfigureAwait(false);
        return FileScanGrpcContractMapper.ToProto(FileScanScanResponseFactory.ToScanResponse(engineResult));
    }

    public override async Task<ScanReferenceResponse> ScanReference(
        AdaskoTheBeAsT.FileScan.Grpc.V1.ScanReferenceRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var mapped = FileScanGrpcContractMapper.FromProto(request);
        ValidateOptionsOrThrow(mapped.Options);

        var result = await _referenceScannerService
            .ScanReferenceAsync(mapped, context.CancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.ToProto(result);
    }

    public override async Task<AdaskoTheBeAsT.FileScan.Grpc.V1.EnginesStatusResponse> GetEnginesStatus(
        GetEnginesStatusRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var status = await FileScanEngineReadinessHealthCheck
            .CollectEnginesStatusAsync(
                _serviceProvider,
                _registrations,
                _scanEngine,
                timeProvider,
                context.CancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.ToProto(status);
    }

    private static async Task PumpChunksToPipeAsync(
        IAsyncStreamReader<ScanStreamRequest> requestStream,
        PipeWriter writer,
        long? expectedLength,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        Exception? completionError = null;
        long totalBytes = 0;

        try
        {
            while (await requestStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                var item = requestStream.Current;
                if (item.PayloadCase != ScanStreamRequest.PayloadOneofCase.Chunk)
                {
                    throw new InvalidDataException("All messages after ScanStreamHeader must be binary chunks.");
                }

                var chunk = item.Chunk.Memory;
                if (chunk.IsEmpty)
                {
                    continue;
                }

                totalBytes += chunk.Length;
                if (totalBytes > maxFileBytes)
                {
                    throw new FileScanPayloadTooLargeException(maxFileBytes, totalBytes);
                }

                if (expectedLength.HasValue
                    && totalBytes > expectedLength.Value)
                {
                    throw new InvalidDataException("Stream supplied more bytes than declared in expected_length.");
                }

                var flushResult = await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (flushResult.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            completionError = ex;
            if (ex is not OperationCanceledException)
            {
                throw;
            }
        }
        finally
        {
            await writer.CompleteAsync(completionError).ConfigureAwait(false);
        }
    }

    private async Task<(long? ExpectedLength, ScanEngineOptions? Options)> ReadAndValidateHeaderAsync(
        IAsyncStreamReader<ScanStreamRequest> requestStream,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        if (!await requestStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("ScanStream requires a leading header message.");
        }

        var first = requestStream.Current;
        if (first.PayloadCase != ScanStreamRequest.PayloadOneofCase.Header
            || first.Header is null)
        {
            throw new InvalidDataException("First ScanStream message must be a ScanStreamHeader.");
        }

        var header = first.Header;
        long? expectedLength = header.HasExpectedLength ? header.ExpectedLength : null;
        if (expectedLength is < 0)
        {
            throw new InvalidDataException("Declared expected_length cannot be negative.");
        }

        if (expectedLength.HasValue
            && expectedLength.Value > maxFileBytes)
        {
            throw new FileScanPayloadTooLargeException(maxFileBytes, expectedLength.Value);
        }

        var options = FileScanGrpcContractMapper.FromProto(header.Options);
        ValidateOptionsOrThrow(options);
        return (expectedLength, options);
    }

    private void ValidateOptionsOrThrow(ScanEngineOptions? options)
    {
        var error = FileScanScanOptionsValidator.Validate(options, _config);
        if (error is not null)
        {
            throw new ArgumentOutOfRangeException(nameof(options), error);
        }
    }
}
