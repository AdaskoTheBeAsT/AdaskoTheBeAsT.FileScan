namespace AdaskoTheBeAsT.FileScan.Worker.Options;

public sealed class OpenTelemetrySettings
{
    public const string SectionName = "OpenTelemetry";

    public bool Enabled { get; set; }

    public string ServiceName { get; set; } = "AdaskoTheBeAsT.FileScan.Worker";

    public string ServiceNamespace { get; set; } = "security";

    public string? OtlpEndpoint { get; set; }

    public string? OtlpProtocol { get; set; }

    public string? AzureMonitorConnectionString { get; set; }

    public bool EnableTracing { get; set; } = true;

    public bool EnableMetrics { get; set; } = true;

    public bool EnableLogging { get; set; } = true;

    public bool EnableLiveMetrics { get; set; }

    public bool EnableHttpClientInstrumentation { get; set; } = true;

    public bool EnableRuntimeInstrumentation { get; set; } = true;

    public bool EnableProcessInstrumentation { get; set; }

    public double SamplingRatio { get; set; } = 0.05;
}
