using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class ScanJobProcessor : IScanJobProcessor
{
    private readonly IReferenceScannerService _referenceScanner;
    private readonly IVerdictSinkResolver _verdictSinkResolver;
    private readonly IScanEngine _scanEngine;
    private readonly ISpoolCapacityMonitor? _spoolCapacityMonitor;
    private readonly IReadOnlyList<IPostScanAction> _postScanActions;
    private readonly IOptions<WorkerPipelineOptions> _options;
    private readonly ILogger<ScanJobProcessor> _logger;
    private readonly TimeProvider _timeProvider;

#pragma warning disable S107 // Processor coordinates explicit DI services with optional overrides for testability.
    public ScanJobProcessor(
        IReferenceScannerService referenceScanner,
        IVerdictSinkResolver verdictSinkResolver,
        IScanEngine scanEngine,
        IOptions<WorkerPipelineOptions>? options = null,
        ISpoolCapacityMonitor? spoolCapacityMonitor = null,
        IEnumerable<IPostScanAction>? postScanActions = null,
        ILogger<ScanJobProcessor>? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(referenceScanner);
        ArgumentNullException.ThrowIfNull(verdictSinkResolver);
        ArgumentNullException.ThrowIfNull(scanEngine);

        _referenceScanner = referenceScanner;
        _verdictSinkResolver = verdictSinkResolver;
        _scanEngine = scanEngine;
        _options = options ?? Options.Create(new WorkerPipelineOptions());
        _spoolCapacityMonitor = spoolCapacityMonitor;
        _postScanActions = postScanActions is null ? [] : [.. postScanActions];
        _logger = logger ?? NullLogger<ScanJobProcessor>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }
#pragma warning restore S107

    public async Task<JobProcessingOutcome> ProcessAsync(
        IScanJobLease lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();

        var startTimestamp = Stopwatch.GetTimestamp();
        var job = lease.Job;
        using var activity = FileScanTelemetry.StartJobActivity(
            "filescan.worker.process_job",
            lease.TraceParent,
            lease.TraceState,
            job?.JobId,
            job?.CorrelationId,
            job?.StoreName);

        if (job is null
            || string.IsNullOrWhiteSpace(job.JobId))
        {
            var reason = string.IsNullOrWhiteSpace(lease.ParseFailureReason)
                ? "Scan job payload is missing required JobId."
                : lease.ParseFailureReason;
            return await DeadLetterInvalidMessageAsync(
                    lease,
                    nameof(ScanFailureCode.InvalidJob),
                    reason,
                    activity,
                    startTimestamp,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!_verdictSinkResolver.TryGetSink(job.ReplySinkName, out var sink))
        {
            var requestedSink = string.IsNullOrWhiteSpace(job.ReplySinkName) ? "(default)" : job.ReplySinkName.Trim();
            return await DeadLetterInvalidMessageAsync(
                    lease,
                    nameof(ScanFailureCode.ReplySinkNotFound),
                    $"Configured verdict sink '{requestedSink}' was not found in server allowlist.",
                    activity,
                    startTimestamp,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunWithLockRenewalAsync(lease, job, sink, activity, startTimestamp, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static TimeSpan ComputeAbandonDelay(
        int deliveryCount,
        TimeSpan baseDelay,
        TimeSpan maxDelay)
    {
        if (baseDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var clampedMax = maxDelay < baseDelay ? baseDelay : maxDelay;
        var exponent = Math.Clamp(deliveryCount - 1, 0, 10);
        var factor = 1L << exponent;
        var scaledMs = baseDelay.TotalMilliseconds * factor;
        var clampedMs = Math.Min(scaledMs, clampedMax.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(clampedMs);
    }

    private static bool TryClassifyTerminalException(
        Exception exception,
        out ScanVerdict verdict,
        out ScanFailureCode failureCode)
    {
        (verdict, failureCode) = exception switch
        {
            FileScanPayloadTooLargeException => (ScanVerdict.Incomplete, ScanFailureCode.PayloadTooLarge),
            InvalidDataException => (ScanVerdict.Incomplete, ScanFailureCode.LengthMismatch),
            FileScanStoreNotFoundException => (ScanVerdict.Failed, ScanFailureCode.StoreNotFound),
            FileScanInvalidObjectKeyException => (ScanVerdict.Failed, ScanFailureCode.InvalidObjectKey),
            FileScanPayloadNotFoundException => (ScanVerdict.Failed, ScanFailureCode.PayloadNotFound),
            FileScanPayloadVersionMismatchException => (ScanVerdict.Failed, ScanFailureCode.VersionMismatch),
            ArgumentOutOfRangeException => (ScanVerdict.Failed, ScanFailureCode.InvalidScanOptions),
            _ => (ScanVerdict.Failed, ScanFailureCode.None),
        };

        return failureCode != ScanFailureCode.None;
    }

    private static (JobProcessingOutcome Outcome, string TelemetryOutcome) MapVerdictOutcome(ScanVerdict verdict) =>
        verdict switch
        {
            ScanVerdict.Clean => (JobProcessingOutcome.CompletedClean, "clean"),
            ScanVerdict.Infected => (JobProcessingOutcome.CompletedInfected, "infected"),
            ScanVerdict.Incomplete => (JobProcessingOutcome.CompletedIncomplete, "incomplete"),
            _ => (JobProcessingOutcome.CompletedFailed, "failed"),
        };

    private static bool IsTransientEngineFailure(ScanJobResult result) =>
        result.Verdict == ScanVerdict.Failed
        && result.FailureCode is ScanFailureCode.EngineUnavailable or ScanFailureCode.ScanTimeout;

    private static async Task<JobProcessingOutcome> CompleteJobAsync(
        IScanJobLease lease,
        ScanJobResult jobResult,
        Activity? activity,
        long startTimestamp,
        CancellationToken hostCancellationToken)
    {
        await lease.CompleteAsync(hostCancellationToken).ConfigureAwait(false);
        var (outcome, telemetryOutcome) = MapVerdictOutcome(jobResult.Verdict);
        FileScanTelemetry.RecordJobOutcome(
            activity,
            telemetryOutcome,
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            jobResult.Verdict,
            jobResult.FailureCode != ScanFailureCode.None ? jobResult.FailureCode.ToString() : null);
        return outcome;
    }

    private async Task<JobProcessingOutcome> RunWithLockRenewalAsync(
        IScanJobLease lease,
        ScanJob job,
        IVerdictSink sink,
        Activity? activity,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        var pipelineOptions = _options.Value;
        using var processingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (pipelineOptions.MaxProcessingDuration > TimeSpan.Zero)
        {
            processingCts.CancelAfter(pipelineOptions.MaxProcessingDuration);
        }

        using var renewStopCts = CancellationTokenSource.CreateLinkedTokenSource(processingCts.Token);
        var renewTask = RunLockRenewalLoopAsync(lease, pipelineOptions, renewStopCts.Token);

        try
        {
            return await ExecuteJobLifecycleAsync(
                    lease,
                    job,
                    sink,
                    pipelineOptions,
                    activity,
                    startTimestamp,
                    processingCts.Token,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await renewStopCts.CancelAsync().ConfigureAwait(false);
            await renewTask.ConfigureAwait(false);
        }
    }

#pragma warning disable S107 // Internal pipeline method receives validated job context and timing tokens explicitly.
    private async Task<JobProcessingOutcome> ExecuteJobLifecycleAsync(
        IScanJobLease lease,
        ScanJob job,
        IVerdictSink sink,
        WorkerPipelineOptions pipelineOptions,
        Activity? activity,
        long startTimestamp,
        CancellationToken processingToken,
        CancellationToken hostCancellationToken)
    {
        var (jobResult, failureReason) = await EvaluateAndRunPostActionsAsync(
                job,
                pipelineOptions,
                processingToken,
                hostCancellationToken)
            .ConfigureAwait(false);

        if (failureReason is not null)
        {
            return await HandleTransientFailureAsync(
                    lease,
                    pipelineOptions,
                    failureReason,
                    activity,
                    startTimestamp,
                    hostCancellationToken)
                .ConfigureAwait(false);
        }

        var publishSucceeded = await TryPublishVerdictAsync(
                sink,
                jobResult!,
                lease.TraceParent,
                lease.TraceState,
                hostCancellationToken)
            .ConfigureAwait(false);
        if (!publishSucceeded)
        {
            return await HandleTransientFailureAsync(
                    lease,
                    pipelineOptions,
                    "VerdictPublishFault",
                    activity,
                    startTimestamp,
                    hostCancellationToken)
                .ConfigureAwait(false);
        }

        return await CompleteJobAsync(lease, jobResult!, activity, startTimestamp, hostCancellationToken)
            .ConfigureAwait(false);
    }
#pragma warning restore S107

    private async Task<(ScanJobResult? Result, string? TransientReason)> EvaluateAndRunPostActionsAsync(
        ScanJob job,
        WorkerPipelineOptions pipelineOptions,
        CancellationToken processingToken,
        CancellationToken hostCancellationToken)
    {
        var (result, transientFailure) = await EvaluateJobAsync(
                job,
                pipelineOptions,
                processingToken,
                hostCancellationToken)
            .ConfigureAwait(false);
        if (transientFailure is not null)
        {
            return (null, transientFailure.GetType().Name);
        }

        var jobResult = result!;
        if (IsTransientEngineFailure(jobResult))
        {
            return (null, jobResult.FailureCode.ToString());
        }

        var postScanFailure = await TryRunPostScanActionsAsync(job, jobResult, pipelineOptions, processingToken)
            .ConfigureAwait(false);
        return postScanFailure is not null
            ? (null, postScanFailure.GetType().Name)
            : (jobResult, null);
    }

    private async Task<(ScanJobResult? Result, Exception? TransientFailure)> EvaluateJobAsync(
        ScanJob job,
        WorkerPipelineOptions pipelineOptions,
        CancellationToken processingToken,
        CancellationToken hostCancellationToken)
    {
        try
        {
            EnsureSpoolCapacityBeforeDownload(job);
            var result = await ExecuteReferenceScanAsync(job, processingToken).ConfigureAwait(false);
            return (result, null);
        }
        catch (OperationCanceledException) when (hostCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (processingToken.IsCancellationRequested
                                                 && pipelineOptions.MaxProcessingDuration > TimeSpan.Zero)
        {
            return (
                BuildTerminalFailureResult(job, ScanVerdict.Incomplete, ScanFailureCode.ScanTimeout),
                null);
        }
        catch (Exception ex) when (TryClassifyTerminalException(ex, out var verdict, out var failureCode))
        {
            return (BuildTerminalFailureResult(job, verdict, failureCode, ex.Message), null);
        }
        catch (Exception ex) when (ex is FileScanStagingBusyException
                                       or FileScanTransientStorageException
                                       or FileScanTransientBrokerException
                                       or TransientBrokerException
                                       or HttpRequestException
                                       or TimeoutException
                                       or IOException)
        {
            return (null, ex);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private async Task<ScanJobResult> ExecuteReferenceScanAsync(
        ScanJob job,
        CancellationToken processingToken)
    {
        var referenceRequest = new ScanReferenceRequest
        {
            StoreName = job.StoreName,
            ObjectKey = job.ObjectKey,
            ExpectedVersion = job.ExpectedVersion,
            ExpectedLength = job.ExpectedLength,
            Options = job.Options,
        };

        var scanEnvelope = await _referenceScanner
            .ScanReferenceAsync(referenceRequest, processingToken)
            .ConfigureAwait(false);

        return new ScanJobResult
        {
            JobId = job.JobId,
            CorrelationId = job.CorrelationId,
            StoreName = scanEnvelope.StoreName,
            ObjectKey = scanEnvelope.ObjectKey,
            ScannedVersion = scanEnvelope.ScannedVersion,
            ScannedBytes = scanEnvelope.ScannedBytes,
            Verdict = scanEnvelope.Verdict,
            Engines = scanEnvelope.Engines,
            FailureCode = scanEnvelope.FailureCode,
            ErrorMessage = scanEnvelope.ErrorMessage,
            CompletedAtUtc = _timeProvider.GetUtcNow(),
        };
    }

    private void EnsureSpoolCapacityBeforeDownload(ScanJob job)
    {
        if (_spoolCapacityMonitor is null)
        {
            return;
        }

        var requiredBytes = job.ExpectedLength is > 0
            ? Math.Min(job.ExpectedLength.Value, _scanEngine.MaximumFileBytes)
            : 1L;
        if (!_spoolCapacityMonitor.HasCapacity(requiredBytes))
        {
            throw new FileScanStagingBusyException(
                requiredBytes,
                _spoolCapacityMonitor.AvailableSpoolBytes,
                _spoolCapacityMonitor.ActiveSpools,
                _spoolCapacityMonitor.MaxConcurrentSpools);
        }
    }

    private ScanJobResult BuildTerminalFailureResult(
        ScanJob job,
        ScanVerdict verdict,
        ScanFailureCode failureCode,
        string? errorMessage = null) =>
        new()
        {
            JobId = job.JobId,
            CorrelationId = job.CorrelationId,
            StoreName = job.StoreName,
            ObjectKey = job.ObjectKey,
            Verdict = verdict,
            FailureCode = failureCode,
            ErrorMessage = errorMessage,
            CompletedAtUtc = _timeProvider.GetUtcNow(),
        };

    private Task<Exception?> TryRunPostScanActionsAsync(
        ScanJob job,
        ScanJobResult result,
        WorkerPipelineOptions pipelineOptions,
        CancellationToken cancellationToken) =>
        result.Verdict is ScanVerdict.Clean or ScanVerdict.Infected && _postScanActions.Count > 0
            ? ExecutePostScanActionsAsync(job, result, pipelineOptions, cancellationToken)
            : Task.FromResult<Exception?>(null);

    private async Task<Exception?> ExecutePostScanActionsAsync(
        ScanJob job,
        ScanJobResult result,
        WorkerPipelineOptions pipelineOptions,
        CancellationToken cancellationToken)
    {
        foreach (var action in _postScanActions.Where(a => a.CanHandle(job.StoreName)))
        {
            try
            {
                await action.ExecuteAsync(job, result, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (pipelineOptions.PostScanActionFailureMode == PostScanActionFailureMode.TransientRetry)
                {
                    return ex;
                }

                FileScanWorkerLogMessages.LogPostScanActionWarning(
                    _logger,
                    action.ActionName,
                    job.JobId,
                    job.StoreName,
                    ex);
            }
        }

        return null;
    }

    private async Task<bool> TryPublishVerdictAsync(
        IVerdictSink sink,
        ScanJobResult result,
        string? fallbackTraceParent,
        string? fallbackTraceState,
        CancellationToken cancellationToken)
    {
        using var publishActivity = FileScanTelemetry.StartVerdictPublishActivity(
            sink.SinkName,
            result.JobId,
            result.Verdict);
        var (extractedTraceParent, extractedTraceState) = FileScanTelemetry.ExtractTraceContext(publishActivity);
        var traceParent = extractedTraceParent ?? fallbackTraceParent;
        var traceState = extractedTraceState ?? fallbackTraceState;

        try
        {
            await sink.PublishAsync(
                    result,
                    new VerdictPublishContext(traceParent, traceState),
                    cancellationToken)
                .ConfigureAwait(false);
            FileScanTelemetry.RecordVerdictPublished(publishActivity, sink.SinkName, succeeded: true);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            FileScanTelemetry.RecordVerdictPublished(publishActivity, sink.SinkName, succeeded: false);
            FileScanWorkerLogMessages.LogVerdictPublishFailed(_logger, result.JobId, sink.SinkName, ex);
            return false;
        }
    }

    private async Task<JobProcessingOutcome> HandleTransientFailureAsync(
        IScanJobLease lease,
        WorkerPipelineOptions pipelineOptions,
        string reason,
        Activity? activity,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        var maxDeliveries = Math.Max(1, pipelineOptions.MaxDeliveryCount);
        if (lease.DeliveryCount >= maxDeliveries)
        {
            FileScanWorkerLogMessages.LogDeadLetteringDelivery(_logger, lease.DeliveryId, reason);
            await lease.DeadLetterAsync(
                    reason,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Exceeded maximum delivery attempts ({maxDeliveries})."),
                    cancellationToken)
                .ConfigureAwait(false);
            FileScanTelemetry.RecordJobOutcome(
                activity,
                "dead_lettered",
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                failureCode: reason);
            return JobProcessingOutcome.DeadLettered;
        }

        var delay = ComputeAbandonDelay(
            lease.DeliveryCount,
            pipelineOptions.BaseAbandonDelay,
            pipelineOptions.MaxAbandonDelay);
        FileScanWorkerLogMessages.LogAbandoningDelivery(
            _logger,
            lease.DeliveryId,
            lease.DeliveryCount,
            maxDeliveries,
            delay.TotalSeconds,
            reason);

        await lease.AbandonAsync(delay, reason, cancellationToken).ConfigureAwait(false);
        FileScanTelemetry.RecordJobOutcome(
            activity,
            "retried",
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            failureCode: reason);
        return JobProcessingOutcome.AbandonedForRetry;
    }

    private async Task<JobProcessingOutcome> DeadLetterInvalidMessageAsync(
        IScanJobLease lease,
        string reason,
        string description,
        Activity? activity,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        FileScanWorkerLogMessages.LogDeadLetteringDelivery(_logger, lease.DeliveryId, reason);
        await lease.DeadLetterAsync(reason, description, cancellationToken).ConfigureAwait(false);
        FileScanTelemetry.RecordJobOutcome(
            activity,
            "dead_lettered",
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            failureCode: reason);
        return JobProcessingOutcome.DeadLettered;
    }

    private async Task RunLockRenewalLoopAsync(
        IScanJobLease lease,
        WorkerPipelineOptions pipelineOptions,
        CancellationToken cancellationToken)
    {
        var interval = lease.RecommendedRenewInterval ?? pipelineOptions.DefaultLockRenewInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await RenewLeaseSafelyAsync(lease, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Trace.WriteLine($"Lock renewal loop stopped for delivery '{lease.DeliveryId}'.");
        }
    }

    private async Task RenewLeaseSafelyAsync(
        IScanJobLease lease,
        CancellationToken cancellationToken)
    {
        try
        {
            await lease.RenewLockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            FileScanWorkerLogMessages.LogLockRenewalFailed(_logger, lease.DeliveryId, ex);
        }
    }
}
