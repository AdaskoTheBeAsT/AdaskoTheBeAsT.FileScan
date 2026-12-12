using System;
using System.Collections.Generic;
using System.Reflection;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
#if FILESCAN_INCLUDE_AZURE_MONITOR
using Azure.Monitor.OpenTelemetry.AspNetCore;
#endif
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class OpenTelemetryExtensions
{
    public static OpenTelemetryActivationInfo AddOptionalFileScanOpenTelemetry(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<OpenTelemetrySettings>()
            .BindConfiguration(OpenTelemetrySettings.SectionName)
            .Validate(
                static s => s.SamplingRatio is >= 0.0 and <= 1.0,
                "OpenTelemetry:SamplingRatio must be between 0.0 and 1.0.")
            .ValidateOnStart();

        var settings = new OpenTelemetrySettings();
        builder.Configuration.GetSection(OpenTelemetrySettings.SectionName).Bind(settings);

        var serviceName = string.IsNullOrWhiteSpace(settings.ServiceName)
            ? "AdaskoTheBeAsT.FileScan.WebApi"
            : settings.ServiceName.Trim();

        if (!settings.Enabled)
        {
            return OpenTelemetryActivationInfo.Disabled(serviceName);
        }

        var otlpEndpoint = FirstNonEmpty(
            settings.OtlpEndpoint,
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var azureMonitorConnectionString = FirstNonEmpty(
            settings.AzureMonitorConnectionString,
            builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]);

        var otlpEnabled = !string.IsNullOrWhiteSpace(otlpEndpoint);
#if FILESCAN_INCLUDE_AZURE_MONITOR
        var azureMonitorEnabled = !string.IsNullOrWhiteSpace(azureMonitorConnectionString);
#else
        const bool azureMonitorEnabled = false;
#endif
        if (!otlpEnabled
            && !azureMonitorEnabled)
        {
            return OpenTelemetryActivationInfo.Disabled(serviceName);
        }

        return ConfigurePipeline(
            builder,
            settings,
            serviceName,
            otlpEnabled ? ParseOtlpEndpoint(otlpEndpoint!) : null,
            azureMonitorEnabled ? azureMonitorConnectionString : null);
    }

    private static OpenTelemetryActivationInfo ConfigurePipeline(
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings,
        string serviceName,
        Uri? otlpUri,
        string? azureMonitorConnectionString)
    {
        var otlpProtocol = ResolveOtlpProtocol(
            FirstNonEmpty(settings.OtlpProtocol, builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"]));
        var otelBuilder = builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => ConfigureResource(resource, builder, settings, serviceName));

        ConfigureTracing(otelBuilder, settings, otlpUri, otlpProtocol);
        ConfigureMetrics(otelBuilder, settings, otlpUri, otlpProtocol);
        ConfigureLogging(builder, settings, otlpUri, otlpProtocol, serviceName);

        var azureMonitorEnabled = !string.IsNullOrWhiteSpace(azureMonitorConnectionString);
#if FILESCAN_INCLUDE_AZURE_MONITOR
        if (azureMonitorEnabled)
        {
            otelBuilder.UseAzureMonitor(options =>
            {
                options.ConnectionString = azureMonitorConnectionString;
                options.EnableLiveMetrics = settings.EnableLiveMetrics;
                options.SamplingRatio = (float)Math.Clamp(settings.SamplingRatio, 0.0, 1.0);
            });
        }
#else
        _ = azureMonitorConnectionString;
#endif

        return new OpenTelemetryActivationInfo(
            Enabled: true,
            ServiceName: serviceName,
            OtlpEnabled: otlpUri is not null,
            AzureMonitorEnabled: azureMonitorEnabled,
            TracingEnabled: settings.EnableTracing,
            MetricsEnabled: settings.EnableMetrics,
            LoggingEnabled: settings.EnableLogging);
    }

    private static void ConfigureResource(
        ResourceBuilder resource,
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings,
        string serviceName)
    {
        var attributes = new List<KeyValuePair<string, object>>
        {
            new("deployment.environment.name", builder.Environment.EnvironmentName),
        };
        if (!string.IsNullOrWhiteSpace(settings.ServiceNamespace))
        {
            attributes.Add(new KeyValuePair<string, object>("service.namespace", settings.ServiceNamespace.Trim()));
        }

        resource
            .AddService(serviceName: serviceName, serviceVersion: ResolveServiceVersion())
            .AddAttributes(attributes);
    }

    private static void ConfigureTracing(
        OpenTelemetryBuilder otelBuilder,
        OpenTelemetrySettings settings,
        Uri? otlpUri,
        OtlpExportProtocol? otlpProtocol)
    {
        if (!settings.EnableTracing)
        {
            return;
        }

        otelBuilder.WithTracing(tracing =>
        {
            tracing
                .AddSource(FileScanTelemetry.ActivitySourceName)
                .AddSource("AdaskoTheBeAsT.ClamAV.Client")
                .SetSampler(
                    new ParentBasedSampler(new TraceIdRatioBasedSampler(Math.Clamp(settings.SamplingRatio, 0.0, 1.0))))
                .AddAspNetCoreInstrumentation(static o =>
                {
                    o.RecordException = true;
                    o.Filter = static ctx =>
                        !ctx.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);
                });

            if (settings.EnableHttpClientInstrumentation)
            {
                tracing.AddHttpClientInstrumentation(static o => o.RecordException = true);
            }

            if (otlpUri is not null)
            {
                tracing.AddOtlpExporter(o =>
                {
                    o.Endpoint = otlpUri;
                    if (otlpProtocol.HasValue)
                    {
                        o.Protocol = otlpProtocol.Value;
                    }
                });
            }
        });
    }

    private static void ConfigureMetrics(
        OpenTelemetryBuilder otelBuilder,
        OpenTelemetrySettings settings,
        Uri? otlpUri,
        OtlpExportProtocol? otlpProtocol)
    {
        if (!settings.EnableMetrics)
        {
            return;
        }

        otelBuilder.WithMetrics(metrics =>
        {
            metrics
                .AddMeter(FileScanTelemetry.MeterName)
                .AddMeter("AdaskoTheBeAsT.ClamAV.Client")
                .AddAspNetCoreInstrumentation();

            if (settings.EnableHttpClientInstrumentation)
            {
                metrics.AddHttpClientInstrumentation();
            }

            if (settings.EnableRuntimeInstrumentation)
            {
                metrics.AddRuntimeInstrumentation();
            }

            if (settings.EnableProcessInstrumentation)
            {
                metrics.AddProcessInstrumentation();
            }

            if (otlpUri is not null)
            {
                metrics.AddOtlpExporter(o =>
                {
                    o.Endpoint = otlpUri;
                    if (otlpProtocol.HasValue)
                    {
                        o.Protocol = otlpProtocol.Value;
                    }
                });
            }
        });
    }

    private static void ConfigureLogging(
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings,
        Uri? otlpUri,
        OtlpExportProtocol? otlpProtocol,
        string serviceName)
    {
        if (!settings.EnableLogging
            || otlpUri is null)
        {
            return;
        }

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.SetResourceBuilder(
                ResourceBuilder.CreateDefault()
                    .AddService(serviceName: serviceName, serviceVersion: ResolveServiceVersion()));
            logging.AddOtlpExporter(o =>
            {
                o.Endpoint = otlpUri;
                if (otlpProtocol.HasValue)
                {
                    o.Protocol = otlpProtocol.Value;
                }
            });
        });
    }

    private static Uri ParseOtlpEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"OpenTelemetry:OtlpEndpoint '{endpoint}' must be a valid HTTP or HTTPS absolute URI.");
        }

        return uri;
    }

    private static OtlpExportProtocol? ResolveOtlpProtocol(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "grpc" => OtlpExportProtocol.Grpc,
            "http/protobuf" or "httpprotobuf" => OtlpExportProtocol.HttpProtobuf,
            _ => throw new InvalidOperationException($"Unsupported OpenTelemetry:OtlpProtocol '{raw}'."),
        };
    }

    private static string ResolveServiceVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "1.0.0";

    private static string? FirstNonEmpty(
        string? primary,
        string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary.Trim();
        }

        return !string.IsNullOrWhiteSpace(fallback) ? fallback.Trim() : null;
    }

    internal sealed record OpenTelemetryActivationInfo(
        bool Enabled,
        string ServiceName,
        bool OtlpEnabled,
        bool AzureMonitorEnabled,
        bool TracingEnabled,
        bool MetricsEnabled,
        bool LoggingEnabled)
    {
        public static OpenTelemetryActivationInfo Disabled(string serviceName) =>
            new(
                Enabled: false,
                ServiceName: serviceName,
                OtlpEnabled: false,
                AzureMonitorEnabled: false,
                TracingEnabled: false,
                MetricsEnabled: false,
                LoggingEnabled: false);

        public void LogIfEnabled(ILogger logger)
        {
            if (Enabled)
            {
                WebApiLogMessages.LogOpenTelemetryEnabled(
                    logger,
                    ServiceName,
                    OtlpEnabled,
                    AzureMonitorEnabled,
                    TracingEnabled,
                    MetricsEnabled,
                    LoggingEnabled);
            }
        }
    }
}
