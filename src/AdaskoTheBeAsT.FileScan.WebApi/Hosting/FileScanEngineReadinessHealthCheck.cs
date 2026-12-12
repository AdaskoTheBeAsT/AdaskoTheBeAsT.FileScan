using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AdaskoTheBeAsT.FileScan.WebApi.Hosting;

internal sealed class FileScanEngineReadinessHealthCheck(
    IScanEngine scanEngine)
    : IHealthCheck
{
    private readonly IScanEngine _scanEngine =
        scanEngine ?? throw new ArgumentNullException(nameof(scanEngine));

    public static async Task<EnginesStatusResponse> CollectEnginesStatusAsync(
        IServiceProvider serviceProvider,
        IEnumerable<ScanEngineRegistration> registrations,
        IScanEngine activeEngine,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(activeEngine);

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var registrationList = registrations.ToList();
        if (registrationList.Count == 0)
        {
            var single = await CheckEngineSafelyAsync(activeEngine, cancellationToken).ConfigureAwait(false);
            return new EnginesStatusResponse
            {
                Engines = [single],
                CheckedAtUtc = now,
            };
        }

        var tasks = new Task<ScanEngineHealth>[registrationList.Count];
        for (var i = 0; i < registrationList.Count; i++)
        {
            var engine = registrationList[i].ResolveEngine(serviceProvider);
            tasks[i] = CheckEngineSafelyAsync(engine, cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new EnginesStatusResponse
        {
            Engines = results,
            CheckedAtUtc = now,
        };
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var health = await _scanEngine.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["engineName"] = health.EngineName,
            ["isHealthy"] = health.IsHealthy,
        };
        if (!string.IsNullOrWhiteSpace(health.EngineVersion))
        {
            data["engineVersion"] = health.EngineVersion;
        }

        if (!string.IsNullOrWhiteSpace(health.RulesOrDatabaseVersion))
        {
            data["rulesOrDatabaseVersion"] = health.RulesOrDatabaseVersion;
        }

        if (health.IsHealthy)
        {
            return HealthCheckResult.Healthy(
                health.Description
                ?? string.Create(CultureInfo.InvariantCulture, $"Engine '{health.EngineName}' is healthy."),
                data);
        }

        return HealthCheckResult.Unhealthy(
            health.Description
            ?? string.Create(CultureInfo.InvariantCulture, $"Engine '{health.EngineName}' is unhealthy."),
            data: data);
    }

    private static async Task<ScanEngineHealth> CheckEngineSafelyAsync(
        IScanEngine engine,
        CancellationToken cancellationToken)
    {
        try
        {
            return await engine.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScanEngineHealth(
                EngineName: engine.EngineName,
                IsHealthy: false,
                Description: ex.Message);
        }
    }
}
