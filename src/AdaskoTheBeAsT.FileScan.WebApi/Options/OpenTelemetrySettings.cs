using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class OpenTelemetrySettings
{
    public const string SectionName = "OpenTelemetry";

    public bool Enabled { get; set; }

    public string ServiceName { get; set; } = "AdaskoTheBeAsT.FileScan.WebApi";

    public string ServiceNamespace { get; set; } = "security";

    [SuppressMessage(
        "Design",
        "CA1056:URI-like properties should not be strings",
        Justification = "Configuration binding uses string URLs.")]
    [SuppressMessage(
        "Major Code Smell",
        "S3996:URI properties should not be strings",
        Justification = "Configuration binding uses string URLs.")]
    public string OtlpEndpoint { get; set; } = string.Empty;

    public string OtlpProtocol { get; set; } = string.Empty;

    public string AzureMonitorConnectionString { get; set; } = string.Empty;

    public bool EnableTracing { get; set; } = true;

    public bool EnableMetrics { get; set; } = true;

    public bool EnableLogging { get; set; } = true;

    public bool EnableLiveMetrics { get; set; }

    public bool EnableHttpClientInstrumentation { get; set; } = true;

    public bool EnableRuntimeInstrumentation { get; set; } = true;

    public bool EnableProcessInstrumentation { get; set; }

    public double SamplingRatio { get; set; } = 0.05;
}
