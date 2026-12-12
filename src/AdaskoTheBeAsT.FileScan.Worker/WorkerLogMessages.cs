using System;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.Worker;

internal static partial class WorkerLogMessages
{
    [LoggerMessage(
        EventId = 7001,
        Level = LogLevel.Information,
        Message = "No IScanJobSource registrations detected; FileScan worker consumer will remain idle.")]
    public static partial void LogNoJobSourcesConfigured(ILogger logger);

    [LoggerMessage(
        EventId = 7002,
        Level = LogLevel.Information,
        Message =
            "Starting FileScan worker consumer with {SourceCount} job source(s) and effective concurrency {EffectiveConcurrency}.")]
    public static partial void LogWorkerConsumerStarting(
        ILogger logger,
        int sourceCount,
        int effectiveConcurrency);

    [LoggerMessage(
        EventId = 7003,
        Level = LogLevel.Information,
        Message = "FileScan worker consumer stopped cleanly.")]
    public static partial void LogWorkerConsumerStopped(ILogger logger);

    [LoggerMessage(
        EventId = 7004,
        Level = LogLevel.Warning,
        Message =
            "Job source '{SourceName}' failed to receive messages (consecutive failures: {ConsecutiveFailures}); backing off for {BackoffSeconds:F1}s.")]
    public static partial void LogSourceReceiveFailed(
        ILogger logger,
        string sourceName,
        int consecutiveFailures,
        double backoffSeconds,
        Exception exception);

    [LoggerMessage(
        EventId = 7005,
        Level = LogLevel.Error,
        Message = "Unhandled exception while processing delivery '{DeliveryId}'.")]
    public static partial void LogUnhandledJobProcessingException(
        ILogger logger,
        string deliveryId,
        Exception exception);

    [LoggerMessage(
        EventId = 7006,
        Level = LogLevel.Warning,
        Message = "Failed to dispose lease for delivery '{DeliveryId}'.")]
    public static partial void LogLeaseDisposeFailed(
        ILogger logger,
        string deliveryId,
        Exception exception);

    [LoggerMessage(
        EventId = 7007,
        Level = LogLevel.Warning,
        Message = "Failed to abandon lease for delivery '{DeliveryId}' during worker shutdown.")]
    public static partial void LogLeaseAbandonOnShutdownFailed(
        ILogger logger,
        string deliveryId,
        Exception exception);

    [LoggerMessage(
        EventId = 7008,
        Level = LogLevel.Information,
        Message = "Draining {InFlightCount} in-flight scan job(s) with timeout {TimeoutSeconds:F1}s.")]
    public static partial void LogDrainingInFlightJobs(
        ILogger logger,
        int inFlightCount,
        double timeoutSeconds);

    [LoggerMessage(
        EventId = 7009,
        Level = LogLevel.Warning,
        Message = "Shutdown drain timeout elapsed with {RemainingCount} scan job(s) still running.")]
    public static partial void LogDrainTimedOut(
        ILogger logger,
        int remainingCount);

    [LoggerMessage(
        EventId = 7010,
        Level = LogLevel.Information,
        Message =
            "OpenTelemetry enabled for {ServiceName} (OTLP={OtlpEnabled}, AzureMonitor={AzureMonitorEnabled}, Tracing={TracingEnabled}, Metrics={MetricsEnabled}, Logging={LoggingEnabled}).")]
    public static partial void LogOpenTelemetryEnabled(
        ILogger logger,
        string serviceName,
        bool otlpEnabled,
        bool azureMonitorEnabled,
        bool tracingEnabled,
        bool metricsEnabled,
        bool loggingEnabled);

    [LoggerMessage(
        EventId = 7011,
        Level = LogLevel.Debug,
        Message = "Worker operation canceled due to host shutdown ({Operation}).")]
    public static partial void LogShutdownCancellation(
        ILogger logger,
        string operation);

    [LoggerMessage(
        EventId = 7012,
        Level = LogLevel.Warning,
        Message =
            "Configuration section '{LegacySection}' is deprecated and will be removed in 2.0. Migrate filesystem stores to '{ReplacementSection}'.")]
    public static partial void LogDeprecatedPayloadStoreConfiguration(
        ILogger logger,
        string legacySection,
        string replacementSection);
}
