using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Worker.Options;
using AdaskoTheBeAsT.Messaging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Worker.Hosting;

/// <summary>
/// Headless multi-cloud queue consumer that bounds in-flight scan jobs to
/// <c>min(MaxConcurrency, MaxConcurrentSpools)</c> and gates queue receives on
/// <see cref="ISpoolCapacityMonitor"/> availability so cloud queue visibility timeouts do not expire
/// while local spool disk budget is exhausted.
/// </summary>
public sealed class FileScanWorkerConsumerHostedService : BackgroundService
{
    private readonly IReadOnlyList<IScanJobSource> _sources;
    private readonly IScanJobProcessor _processor;
    private readonly ISpoolCapacityMonitor _spoolCapacityMonitor;
    private readonly WorkerConsumerHealthState _healthState;
    private readonly WorkerPipelineOptions _pipelineOptions;
    private readonly WorkerHostOptions _hostOptions;
    private readonly ILogger<FileScanWorkerConsumerHostedService> _logger;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<long, Task> _inFlightTasks = new();
    private readonly int _effectiveConcurrency;
    private readonly long _minFreeSpoolBytes;
    private long _nextTaskId;

#pragma warning disable S107 // Hosted service receives explicit DI collaborators for testability.
    public FileScanWorkerConsumerHostedService(
        IEnumerable<IScanJobSource> sources,
        IScanJobProcessor processor,
        IScanEngine scanEngine,
        ISpoolCapacityMonitor spoolCapacityMonitor,
        WorkerConsumerHealthState healthState,
        IOptions<WorkerPipelineOptions> pipelineOptions,
        IOptions<WorkerHostOptions> hostOptions,
        ILogger<FileScanWorkerConsumerHostedService> logger,
        IEnumerable<IMessageSource>? messageSources = null,
        IOptions<FileScanMessagingBridgeOptions>? bridgeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(processor);
        ArgumentNullException.ThrowIfNull(scanEngine);
        ArgumentNullException.ThrowIfNull(spoolCapacityMonitor);
        ArgumentNullException.ThrowIfNull(healthState);
        ArgumentNullException.ThrowIfNull(pipelineOptions);
        ArgumentNullException.ThrowIfNull(hostOptions);
        ArgumentNullException.ThrowIfNull(logger);

        var combinedSources = sources.ToList();
        if (messageSources is not null)
        {
            var existingNames = new HashSet<string>(
                combinedSources.Select(static s => s.SourceName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var bridge = bridgeOptions?.Value ?? new FileScanMessagingBridgeOptions();
            foreach (var messageSource in messageSources.Where(s => existingNames.Add(s.SourceName.Trim())))
            {
                combinedSources.Add(
                    new MessagingScanJobSource(
                        messageSource,
                        bridge.ResolveMapping(messageSource.SourceName)));
            }
        }

        _sources = combinedSources;
        _processor = processor;
        _spoolCapacityMonitor = spoolCapacityMonitor;
        _healthState = healthState;
        _pipelineOptions = pipelineOptions.Value;
        _hostOptions = hostOptions.Value;
        _logger = logger;

        _effectiveConcurrency = ComputeEffectiveConcurrency(_spoolCapacityMonitor, _pipelineOptions);
        _concurrencyGate = new SemaphoreSlim(_effectiveConcurrency, _effectiveConcurrency);
        _minFreeSpoolBytes = ComputeMinFreeSpoolBytes(scanEngine.MaximumFileBytes, _spoolCapacityMonitor, _hostOptions);
    }
#pragma warning restore S107

    internal int EffectiveConcurrency => _effectiveConcurrency;

    internal long MinFreeSpoolBytes => _minFreeSpoolBytes;

    public override void Dispose()
    {
        _concurrencyGate.Dispose();
        base.Dispose();
    }

    internal static int ComputeEffectiveConcurrency(
        ISpoolCapacityMonitor spoolCapacityMonitor,
        WorkerPipelineOptions pipelineOptions)
    {
        var spoolLimit = Math.Max(1, spoolCapacityMonitor.MaxConcurrentSpools);
        if (pipelineOptions.MaxConcurrency is > 0)
        {
            return Math.Min(pipelineOptions.MaxConcurrency.Value, spoolLimit);
        }

        return spoolLimit;
    }

    internal static long ComputeMinFreeSpoolBytes(
        long maxFileBytes,
        ISpoolCapacityMonitor spoolCapacityMonitor,
        WorkerHostOptions hostOptions)
    {
        if (hostOptions.MinFreeSpoolBytesToReceive > 0)
        {
            return hostOptions.MinFreeSpoolBytesToReceive;
        }

        var quarterBudget = Math.Max(1L, spoolCapacityMonitor.SpoolBudgetBytes / 4);
        return Math.Max(1L, Math.Min(Math.Max(1L, maxFileBytes), quarterBudget));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_sources.Count == 0)
        {
            WorkerLogMessages.LogNoJobSourcesConfigured(_logger);
            return;
        }

        WorkerLogMessages.LogWorkerConsumerStarting(_logger, _sources.Count, _effectiveConcurrency);

        var sourceLoops = _sources
            .Select(source => RunSourceLoopAsync(source, stoppingToken))
            .ToArray();

        await Task.WhenAll(sourceLoops).ConfigureAwait(false);
        await DrainInFlightJobsAsync().ConfigureAwait(false);
        WorkerLogMessages.LogWorkerConsumerStopped(_logger);
    }

    private async Task DelaySafelyAsync(
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            WorkerLogMessages.LogShutdownCancellation(_logger, "BackoffDelay");
        }
    }

    private async Task RunSourceLoopAsync(
        IScanJobSource source,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var receiveLimit = ComputeReceiveLimit();
            if (receiveLimit <= 0)
            {
                await DelaySafelyAsync(_pipelineOptions.CapacityBackoffDelay, stoppingToken).ConfigureAwait(false);
                continue;
            }

            IReadOnlyList<IScanJobLease> leases;
            try
            {
                leases = await source
                    .ReceiveAsync(receiveLimit, _pipelineOptions.ReceiveWaitTime, stoppingToken)
                    .ConfigureAwait(false);
                _healthState.RecordSourceReceiveSuccess(source.SourceName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var consecutiveFailures = _healthState.RecordSourceReceiveFailure(source.SourceName);
                var backoff = ComputeErrorBackoff(consecutiveFailures);
                WorkerLogMessages.LogSourceReceiveFailed(
                    _logger,
                    source.SourceName,
                    consecutiveFailures,
                    backoff.TotalSeconds,
                    ex);
                await DelaySafelyAsync(backoff, stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (leases.Count == 0)
            {
                await DelaySafelyAsync(_pipelineOptions.IdleBackoffDelay, stoppingToken).ConfigureAwait(false);
                continue;
            }

            await DispatchLeasesAsync(leases, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task DispatchLeasesAsync(
        IReadOnlyList<IScanJobLease> leases,
        CancellationToken stoppingToken)
    {
        for (var i = 0; i < leases.Count; i++)
        {
            var lease = leases[i];
            if (stoppingToken.IsCancellationRequested)
            {
                await AbandonRemainingLeasesAsync(leases, i).ConfigureAwait(false);
                return;
            }

            try
            {
                await _concurrencyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await AbandonRemainingLeasesAsync(leases, i).ConfigureAwait(false);
                return;
            }

            var taskId = Interlocked.Increment(ref _nextTaskId);
            var task = ProcessSingleLeaseAsync(taskId, lease, stoppingToken);
            _inFlightTasks[taskId] = task;
        }
    }

    private async Task ProcessSingleLeaseAsync(
        long taskId,
        IScanJobLease lease,
        CancellationToken stoppingToken)
    {
        _healthState.IncrementInFlight();
        try
        {
            await _processor.ProcessAsync(lease, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            WorkerLogMessages.LogShutdownCancellation(_logger, lease.DeliveryId);
        }
        catch (Exception ex)
        {
            WorkerLogMessages.LogUnhandledJobProcessingException(_logger, lease.DeliveryId, ex);
        }
        finally
        {
            try
            {
#pragma warning disable IDISP007 // Worker consumer owns leases obtained from IScanJobSource.ReceiveAsync.
                await lease.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
            }
            catch (Exception ex)
            {
                WorkerLogMessages.LogLeaseDisposeFailed(_logger, lease.DeliveryId, ex);
            }

            _healthState.DecrementInFlightAndRecordProcessed();
            _inFlightTasks.TryRemove(taskId, out _);
            _concurrencyGate.Release();
        }
    }

    private async Task AbandonRemainingLeasesAsync(
        IReadOnlyList<IScanJobLease> leases,
        int startIndex)
    {
        for (var j = startIndex; j < leases.Count; j++)
        {
            var remaining = leases[j];
            try
            {
                await remaining
                    .AbandonAsync(TimeSpan.Zero, "Worker shutting down", CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                WorkerLogMessages.LogLeaseAbandonOnShutdownFailed(_logger, remaining.DeliveryId, ex);
            }
            finally
            {
                try
                {
#pragma warning disable IDISP007, IDISP016 // Worker consumer owns leases obtained from IScanJobSource.ReceiveAsync.
                    await remaining.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007, IDISP016
                }
                catch (Exception ex)
                {
                    WorkerLogMessages.LogLeaseDisposeFailed(_logger, remaining.DeliveryId, ex);
                }
            }
        }
    }

    private int ComputeReceiveLimit()
    {
        var availableConcurrency = _concurrencyGate.CurrentCount;
        if (availableConcurrency <= 0)
        {
            return 0;
        }

        var availableSpoolSlots = Math.Max(
            0,
            _spoolCapacityMonitor.MaxConcurrentSpools - _spoolCapacityMonitor.ActiveSpools);
        if (availableSpoolSlots <= 0)
        {
            return 0;
        }

        if (!_spoolCapacityMonitor.HasCapacity(_minFreeSpoolBytes))
        {
            return 0;
        }

        var maxBatch = Math.Max(1, _pipelineOptions.ReceiveBatchSize);
        return Math.Min(maxBatch, Math.Min(availableConcurrency, availableSpoolSlots));
    }

    private TimeSpan ComputeErrorBackoff(int consecutiveFailures)
    {
        var initialMs = Math.Max(100.0, _hostOptions.InitialErrorBackoff.TotalMilliseconds);
        var maxMs = Math.Max(initialMs, _hostOptions.MaxErrorBackoff.TotalMilliseconds);
        var exponent = Math.Min(Math.Max(0, consecutiveFailures - 1), 10);
        var delayMs = Math.Min(maxMs, initialMs * Math.Pow(2, exponent));
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private async Task DrainInFlightJobsAsync()
    {
        var pending = _inFlightTasks.Values.ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        var drainTimeout = _hostOptions.ShutdownDrainTimeout > TimeSpan.Zero
            ? _hostOptions.ShutdownDrainTimeout
            : TimeSpan.FromSeconds(30);
        WorkerLogMessages.LogDrainingInFlightJobs(_logger, pending.Length, drainTimeout.TotalSeconds);

        try
        {
            await Task.WhenAll(pending).WaitAsync(drainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            WorkerLogMessages.LogDrainTimedOut(_logger, _inFlightTasks.Count);
        }
    }
}
