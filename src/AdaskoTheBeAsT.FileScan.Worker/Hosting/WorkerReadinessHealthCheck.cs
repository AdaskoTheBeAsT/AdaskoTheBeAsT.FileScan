using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Worker.Options;
using AdaskoTheBeAsT.Messaging.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Worker.Hosting;

#pragma warning disable S107 // Health check aggregates explicit worker dependencies for readiness reporting.
public sealed class WorkerReadinessHealthCheck(
    IScanEngine scanEngine,
    IEnumerable<IScanJobSource> jobSources,
    IEnumerable<IPayloadStore> payloadStores,
    IEnumerable<IVerdictSink> verdictSinks,
    ISpoolCapacityMonitor spoolCapacityMonitor,
    WorkerConsumerHealthState healthState,
    IOptions<WorkerHostOptions> hostOptions,
    IEnumerable<IMessageSource>? messageSources = null,
    IEnumerable<IMessagePublisher>? messagePublishers = null)
    : IHealthCheck
#pragma warning restore S107
{
    private readonly IScanEngine _scanEngine = scanEngine;

    private readonly int _sourceCount = CountDistinct(
        jobSources.Select(static s => s.SourceName),
        messageSources?.Select(static s => s.SourceName));

    private readonly int _storeCount = payloadStores.Count();

    private readonly int _sinkCount = CountDistinct(
        verdictSinks.Select(static s => s.SinkName),
        messagePublishers?.Select(static p => p.PublisherName));

    private readonly ISpoolCapacityMonitor _spoolCapacityMonitor = spoolCapacityMonitor;
    private readonly WorkerConsumerHealthState _healthState = healthState;
    private readonly WorkerHostOptions _hostOptions = hostOptions.Value;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var engineHealth = await _scanEngine.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["engine"] = engineHealth.EngineName,
            ["engineHealthy"] = engineHealth.IsHealthy,
            ["engineVersions"] = engineHealth.RulesOrDatabaseVersion ?? string.Empty,
            [nameof(jobSources)] = _sourceCount,
            [nameof(payloadStores)] = _storeCount,
            [nameof(verdictSinks)] = _sinkCount,
            ["inFlightJobs"] = _healthState.InFlightJobs,
            ["processedJobs"] = _healthState.ProcessedJobs,
            ["activeSpools"] = _spoolCapacityMonitor.ActiveSpools,
            ["availableSpoolBytes"] = _spoolCapacityMonitor.AvailableSpoolBytes,
        };

        if (!engineHealth.IsHealthy)
        {
            return HealthCheckResult.Unhealthy(
                $"Scan engine '{engineHealth.EngineName}' is unhealthy: {engineHealth.Description}",
                data: data);
        }

        if (_hostOptions.RequireJobSourcesForReadiness
            && _sourceCount == 0)
        {
            return HealthCheckResult.Unhealthy(
                "No IScanJobSource is configured while RequireJobSourcesForReadiness is enabled.",
                data: data);
        }

        var unhealthySources = _healthState.GetUnhealthySources(_hostOptions.UnhealthyBrokerFailureThreshold);
        if (unhealthySources.Count > 0)
        {
            data[nameof(unhealthySources)] = string.Join(", ", unhealthySources);
            return HealthCheckResult.Unhealthy(
                $"One or more job sources exceeded the broker failure threshold: {string.Join(", ", unhealthySources)}.",
                data: data);
        }

        return HealthCheckResult.Healthy(
            $"FileScan worker ready (engine={engineHealth.EngineName}).",
            data: data);
    }

    private static int CountDistinct(
        IEnumerable<string> primary,
        IEnumerable<string>? secondary)
    {
        var set = new HashSet<string>(
            primary.Select(static name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (secondary is not null)
        {
            foreach (var name in secondary)
            {
                set.Add(name.Trim());
            }
        }

        return set.Count;
    }
}
