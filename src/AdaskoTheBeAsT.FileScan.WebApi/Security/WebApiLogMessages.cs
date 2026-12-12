using System;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.WebApi.Security;

internal static partial class WebApiLogMessages
{
    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Warning,
        Message =
            "SECURITY WARNING: Authentication is DISABLED (Authentication:Enabled=false). This mode is permitted ONLY in the Development environment for local debugging and local Docker. Do not expose this instance beyond loopback.")]
    public static partial void LogDevelopmentAuthenticationDisabled(ILogger logger);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Warning,
        Message = "Rejected JWT bearer token: {Reason}")]
    public static partial void LogJwtTokenRejected(
        ILogger logger,
        string reason);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Warning,
        Message = "Rejected revoked JWT bearer token for correlationId '{CorrelationId}'.")]
    public static partial void LogRevokedTokenRejected(
        ILogger logger,
        string correlationId);

    [LoggerMessage(
        EventId = 2004,
        Level = LogLevel.Warning,
        Message = "Request rejected by rate limiter policy '{PolicyName}' for partition '{PartitionKey}' on '{Path}'.")]
    public static partial void LogRateLimitRejected(
        ILogger logger,
        string policyName,
        string partitionKey,
        string path);

    [LoggerMessage(
        EventId = 2005,
        Level = LogLevel.Warning,
        Message = "Handled domain exception ({StatusCode}) for path '{Path}'.")]
    public static partial void LogHandledDomainException(
        ILogger logger,
        Exception exception,
        int statusCode,
        string path);

    [LoggerMessage(
        EventId = 2006,
        Level = LogLevel.Error,
        Message = "Unhandled exception processing request for path '{Path}'.")]
    public static partial void LogUnhandledException(
        ILogger logger,
        Exception exception,
        string path);

    [LoggerMessage(
        EventId = 2007,
        Level = LogLevel.Information,
        Message =
            "OpenTelemetry enabled for service '{ServiceName}' (Otlp={OtlpEnabled}, AzureMonitor={AzureMonitorEnabled}, Tracing={TracingEnabled}, Metrics={MetricsEnabled}, Logging={LoggingEnabled}).")]
    public static partial void LogOpenTelemetryEnabled(
        ILogger logger,
        string serviceName,
        bool otlpEnabled,
        bool azureMonitorEnabled,
        bool tracingEnabled,
        bool metricsEnabled,
        bool loggingEnabled);

    [LoggerMessage(
        EventId = 2008,
        Level = LogLevel.Warning,
        Message =
            "Configuration section '{LegacySection}' is deprecated and will be removed in 2.0. Migrate filesystem stores to '{ReplacementSection}'.")]
    public static partial void LogDeprecatedPayloadStoreConfiguration(
        ILogger logger,
        string legacySection,
        string replacementSection);
}
