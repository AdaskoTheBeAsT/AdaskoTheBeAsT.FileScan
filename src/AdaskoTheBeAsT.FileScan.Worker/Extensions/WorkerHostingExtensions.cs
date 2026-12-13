using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Engine.Composite;
using AdaskoTheBeAsT.FileScan.Worker.Options;
using AdaskoTheBeAsT.Storage.FileSystem;
#if FILESCAN_INCLUDE_ENGINE_CLAMAV
using AdaskoTheBeAsT.FileScan.Engine.ClamAV;
#endif
#if FILESCAN_INCLUDE_ENGINE_YARAX
using AdaskoTheBeAsT.FileScan.Engine.YaraX;
using AdaskoTheBeAsT.YaraX.Interop;
using Microsoft.Extensions.Http.Resilience;
#endif
#if FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
using AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;
#endif
#if FILESCAN_INCLUDE_AWS_S3
using AdaskoTheBeAsT.Storage.AwsS3;
#endif
#if FILESCAN_INCLUDE_AZURE_STORAGE
using AdaskoTheBeAsT.Storage.AzureBlob;
#endif
#if FILESCAN_INCLUDE_GCP_STORAGE
using AdaskoTheBeAsT.Storage.GoogleCloud;
#endif
#if FILESCAN_INCLUDE_AWS_EVENTBRIDGE
using AdaskoTheBeAsT.Messaging.AwsEventBridge;
#endif
#if FILESCAN_INCLUDE_AWS_SNS
using AdaskoTheBeAsT.Messaging.AwsSns;
#endif
#if FILESCAN_INCLUDE_AWS_SQS
using AdaskoTheBeAsT.Messaging.AwsSqs;
#endif
#if FILESCAN_INCLUDE_AZURE_EVENTHUBS
using AdaskoTheBeAsT.Messaging.AzureEventHubs;
#endif
#if FILESCAN_INCLUDE_AZURE_SERVICEBUS
using AdaskoTheBeAsT.Messaging.AzureServiceBus;
#endif
#if FILESCAN_INCLUDE_AZURE_STORAGEQUEUE
using AdaskoTheBeAsT.Messaging.AzureStorageQueue;
#endif
#if FILESCAN_INCLUDE_GCP_PUBSUB
using AdaskoTheBeAsT.Messaging.GoogleCloudPubSub;
#endif
#if FILESCAN_INCLUDE_KAFKA
using AdaskoTheBeAsT.Messaging.Kafka;
#endif
#if FILESCAN_INCLUDE_RABBITMQ
using AdaskoTheBeAsT.Messaging.RabbitMq;
#endif
#if FILESCAN_INCLUDE_RABBITMQ_STREAMS
using AdaskoTheBeAsT.Messaging.RabbitMq.Streams;
#endif
#if FILESCAN_INCLUDE_WEBHOOK
using AdaskoTheBeAsT.Messaging.Webhook;
#endif
#if FILESCAN_INCLUDE_AZURE
using Azure.Monitor.OpenTelemetry.AspNetCore;
#endif
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AdaskoTheBeAsT.FileScan.Worker.Extensions;

internal static class WorkerHostingExtensions
{
    public const string YaraForgeHttpClientName = "YaraForge";

    public static void AddConfiguredScanEngines(
        this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var enabled = ResolveEnabledEngines(builder.Configuration);
        var registeredCount = 0;

#if FILESCAN_INCLUDE_ENGINE_YARAX
        if (enabled.Contains("yarax"))
        {
            builder.Services.AddOptions<YaraXConfiguration>()
                .BindConfiguration(nameof(YaraXConfiguration));
            builder.AddResilientYaraForgeHttpClient();
            builder.Services.AddFileScanYaraXEngine(builder.Configuration, nameof(YaraXConfiguration));
            registeredCount++;
        }
#endif

#if FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
        if (enabled.Contains("yarax-remote"))
        {
            builder.Services.AddFileScanYaraXRemoteEngine(builder.Configuration);
            registeredCount++;
        }
#endif

#if FILESCAN_INCLUDE_ENGINE_CLAMAV
        if (enabled.Contains("clamav"))
        {
            builder.Services.AddFileScanClamAvEngine(builder.Configuration);
            registeredCount++;
        }
#endif

        if (registeredCount == 0)
        {
            throw new InvalidOperationException(
                "No scan engine was enabled. Ensure FileScanEngines:Enabled matches the compiled ScanEngines build flag.");
        }

        if (registeredCount > 1)
        {
            builder.Services.AddFileScanCompositeEngine(builder.Configuration);
        }
    }

    public static void AddConfiguredCloudProviders(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddStorageFileSystem(configuration);
        services.AddStorageFileSystem(configuration, "FileScanPayloadStores:FileSystem");

#if FILESCAN_INCLUDE_AZURE_STORAGE
        services.AddStorageAzureBlob(configuration);
#endif
#if FILESCAN_INCLUDE_AZURE_SERVICEBUS
        services.AddMessagingAzureServiceBus(configuration);
#endif
#if FILESCAN_INCLUDE_AZURE_STORAGEQUEUE
        services.AddMessagingAzureStorageQueue(configuration);
#endif
#if FILESCAN_INCLUDE_AZURE_EVENTHUBS
        services.AddMessagingAzureEventHubs(configuration);
#endif
#if FILESCAN_INCLUDE_AWS_S3
        services.AddStorageAwsS3(configuration);
#endif
#if FILESCAN_INCLUDE_AWS_SQS
        services.AddMessagingAwsSqs(configuration);
#endif
#if FILESCAN_INCLUDE_AWS_SNS
        services.AddMessagingAwsSns(configuration);
#endif
#if FILESCAN_INCLUDE_AWS_EVENTBRIDGE
        services.AddMessagingAwsEventBridge(configuration);
#endif
#if FILESCAN_INCLUDE_GCP_STORAGE
        services.AddStorageGoogleCloud(configuration);
#endif
#if FILESCAN_INCLUDE_GCP_PUBSUB
        services.AddMessagingGoogleCloudPubSub(configuration);
#endif
#if FILESCAN_INCLUDE_KAFKA
        services.AddMessagingKafka(configuration);
#endif
#if FILESCAN_INCLUDE_RABBITMQ
        services.AddMessagingRabbitMq(configuration);
#endif
#if FILESCAN_INCLUDE_RABBITMQ_STREAMS
        services.AddMessagingRabbitMqStreams(configuration);
#endif
#if FILESCAN_INCLUDE_WEBHOOK
        services.AddMessagingWebhook(configuration);
#endif

        var storageTagActions = configuration
            .GetSection(StorageObjectTagPostScanActionOptions.DefaultSectionName)
            .Get<List<StorageObjectTagPostScanActionOptions>>();
        if (storageTagActions is { Count: > 0 })
        {
            services.AddStorageObjectTagPostScanActions(storageTagActions);
        }
    }

    public static void MapWorkerHealthProbes(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks(
            "/health/live",
            new HealthCheckOptions
            {
                Predicate = static _ => false,
                ResponseWriter = WriteHealthProbeJsonAsync,
            });

        app.MapHealthChecks(
            "/health/ready",
            new HealthCheckOptions
            {
                Predicate = static check => check.Tags.Contains("ready"),
                ResponseWriter = WriteHealthProbeJsonAsync,
            });
    }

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

        var otlpEndpoint = FirstNonEmpty(
            settings.OtlpEndpoint,
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var azureMonitorConnectionString = FirstNonEmpty(
            settings.AzureMonitorConnectionString,
            builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]);

        var isActivated = settings.Enabled
                          || !string.IsNullOrWhiteSpace(otlpEndpoint)
                          || !string.IsNullOrWhiteSpace(azureMonitorConnectionString);
        if (!isActivated)
        {
            return OpenTelemetryActivationInfo.Disabled(settings.ServiceName);
        }

        return RegisterOpenTelemetryPipeline(builder, settings, otlpEndpoint, azureMonitorConnectionString);
    }

    internal static HashSet<string> ResolveEnabledEngines(IConfiguration configuration)
    {
        var opts = new ScanEnginesHostOptions();
        configuration.GetSection(ScanEnginesHostOptions.SectionName).Bind(opts);

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (opts.Enabled.Count > 0)
        {
            foreach (var raw in opts.Enabled.Where(static item => !string.IsNullOrWhiteSpace(item)))
            {
                result.Add(raw.Trim().ToLowerInvariant());
            }

            return result;
        }

        // Default auto-selection when FileScanEngines:Enabled is not explicitly specified:
        // - ScanEngines=yarax,clamav (Topology A): enables both yarax and clamav in CompositeScanEngine.
        // - ScanEngines=clamav / yarax / yarax-remote (Topology B/C): enables that single engine.
        // - ScanEngines=all: defaults to in-process yarax so local smoke tests work without clamd.
#if FILESCAN_INCLUDE_ENGINE_YARAX
        result.Add("yarax");
#elif FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
        result.Add("yarax-remote");
#endif
#if FILESCAN_INCLUDE_ENGINE_CLAMAV && !FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
        result.Add("clamav");
#endif
        return result;
    }

#if FILESCAN_INCLUDE_ENGINE_YARAX
    private static void AddResilientYaraForgeHttpClient(this WebApplicationBuilder builder)
    {
        var httpBuilder = builder.Services
            .AddHttpClient(
                YaraForgeHttpClientName,
                static (
                    sp,
                    client) =>
                {
                    var forge = sp.GetRequiredService<IOptions<YaraXConfiguration>>().Value.YaraForge;
                    var timeout = forge.HttpTimeout > TimeSpan.Zero ? forge.HttpTimeout : TimeSpan.FromMinutes(2);
                    client.Timeout = timeout + TimeSpan.FromSeconds(10);
                })
            .ConfigurePrimaryHttpMessageHandler(CreateYaraForgePrimaryHandler)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        httpBuilder
            .AddStandardResilienceHandler()
            .Configure(static (
                resilienceOptions,
                sp) =>
            {
                var forge = sp.GetRequiredService<IOptions<YaraXConfiguration>>().Value.YaraForge;
                var attemptTimeout = forge.HttpTimeout > TimeSpan.Zero
                    ? forge.HttpTimeout
                    : TimeSpan.FromMinutes(2);
                resilienceOptions.AttemptTimeout.Timeout = attemptTimeout;
                resilienceOptions.TotalRequestTimeout.Timeout = TimeSpan.FromTicks(attemptTimeout.Ticks * 2);
                resilienceOptions.CircuitBreaker.SamplingDuration = TimeSpan.FromTicks(attemptTimeout.Ticks * 2);
            });

        builder.Services.AddSingleton<IYaraForgeRuleSyncService>(CreateYaraForgeRuleSyncService);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transfers to IHttpClientFactory primary handler pipeline.")]
    private static HttpMessageHandler CreateYaraForgePrimaryHandler(IServiceProvider sp)
    {
        var forge = sp.GetRequiredService<IOptions<YaraXConfiguration>>().Value.YaraForge;
#pragma warning disable IDISP001 // Ownership transfers to YaraForgeOutboundValidationHandler or HttpClientFactory.
        var sockets = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = !forge.EnforceOutboundUrlValidation,
        };
#pragma warning restore IDISP001

        if (!forge.EnforceOutboundUrlValidation)
        {
            return sockets;
        }

        try
        {
            var allowedHosts = YaraForgeRuleSyncService.BuildEffectiveAllowedHosts(forge);
            return new YaraForgeOutboundValidationHandler(allowedHosts, sockets);
        }
        catch
        {
            sockets.Dispose();
            throw;
        }
    }

    private static YaraForgeRuleSyncService CreateYaraForgeRuleSyncService(IServiceProvider sp)
    {
        var config = sp.GetRequiredService<IOptions<YaraXConfiguration>>().Value;
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var httpClient = factory.CreateClient(YaraForgeHttpClientName);
        var rulesProvider = sp.GetService<IYaraXRulesProvider>();
        var logger = sp.GetService<ILogger<YaraForgeRuleSyncService>>();
        return new YaraForgeRuleSyncService(config, httpClient, rulesProvider, logger);
    }
#endif

    private static System.Threading.Tasks.Task WriteHealthProbeJsonAsync(
        HttpContext httpContext,
        HealthReport report)
    {
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        httpContext.Response.Headers.CacheControl = "no-store";

        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["status"] = report.Status.ToString(),
            ["totalDurationMs"] = Math.Round(report.TotalDuration.TotalMilliseconds, 2, MidpointRounding.AwayFromZero),
        };

        if (report.Entries.Count > 0)
        {
            var checks = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var entry in report.Entries)
            {
                checks[entry.Key] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["status"] = entry.Value.Status.ToString(),
                    ["description"] = entry.Value.Description,
                };
            }

            payload[nameof(checks)] = checks;
        }

        return httpContext.Response.WriteAsync(JsonSerializer.Serialize(payload), httpContext.RequestAborted);
    }

    private static OpenTelemetryActivationInfo RegisterOpenTelemetryPipeline(
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings,
        string? otlpEndpoint,
        string? azureMonitorConnectionString)
    {
        var otlpProtocol = ParseOtlpProtocol(
            FirstNonEmpty(settings.OtlpProtocol, builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"]));
        var serviceVersion = ResolveServiceVersion();
        var samplingRatio = ResolveSamplingRatio(builder, settings);

        var otelBuilder = builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => ConfigureResource(
                resource,
                settings,
                serviceVersion,
                builder.Environment.EnvironmentName));

        if (settings.EnableTracing)
        {
            ConfigureTracing(otelBuilder, settings, samplingRatio, otlpEndpoint, otlpProtocol);
        }

        if (settings.EnableMetrics)
        {
            ConfigureMetrics(otelBuilder, settings, otlpEndpoint, otlpProtocol);
        }

        if (settings.EnableLogging
            && !string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            ConfigureLogging(builder, settings, serviceVersion, otlpEndpoint, otlpProtocol);
        }

        var azureMonitorRegistered = TryConfigureAzureMonitor(
            builder.Services,
            otelBuilder,
            azureMonitorConnectionString,
            settings.EnableLiveMetrics);

        return new OpenTelemetryActivationInfo(
            Enabled: true,
            ServiceName: settings.ServiceName,
            OtlpEnabled: !string.IsNullOrWhiteSpace(otlpEndpoint),
            AzureMonitorEnabled: azureMonitorRegistered,
            TracingEnabled: settings.EnableTracing,
            MetricsEnabled: settings.EnableMetrics,
            LoggingEnabled: settings.EnableLogging);
    }

    private static void ConfigureResource(
        ResourceBuilder resource,
        OpenTelemetrySettings settings,
        string serviceVersion,
        string environmentName)
    {
        var serviceName = string.IsNullOrWhiteSpace(settings.ServiceName)
            ? "AdaskoTheBeAsT.FileScan.Worker"
            : settings.ServiceName.Trim();
        var serviceNamespace = string.IsNullOrWhiteSpace(settings.ServiceNamespace)
            ? "security"
            : settings.ServiceNamespace.Trim();

        resource
            .AddService(
                serviceName: serviceName,
                serviceNamespace: serviceNamespace,
                serviceVersion: serviceVersion,
                serviceInstanceId: Environment.MachineName)
            .AddAttributes(
                new KeyValuePair<string, object>[]
                {
                    new("deployment.environment", environmentName),
                });
    }

    private static void ConfigureTracing(
        OpenTelemetryBuilder otelBuilder,
        OpenTelemetrySettings settings,
        double samplingRatio,
        string? otlpEndpoint,
        OtlpExportProtocol? otlpProtocol)
    {
        otelBuilder.WithTracing(tracing =>
        {
            tracing
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(samplingRatio)))
                .AddSource(FileScanTelemetry.ActivitySourceName);

            if (settings.EnableHttpClientInstrumentation)
            {
                tracing.AddHttpClientInstrumentation(static options => options.RecordException = true);
            }

            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                tracing.AddOtlpExporter(otlp => ApplyOtlpOptions(otlp, otlpEndpoint, otlpProtocol));
            }
        });
    }

    private static void ConfigureMetrics(
        OpenTelemetryBuilder otelBuilder,
        OpenTelemetrySettings settings,
        string? otlpEndpoint,
        OtlpExportProtocol? otlpProtocol)
    {
        otelBuilder.WithMetrics(metrics =>
        {
            metrics.AddMeter(FileScanTelemetry.MeterName);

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

            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                metrics.AddOtlpExporter(otlp => ApplyOtlpOptions(otlp, otlpEndpoint, otlpProtocol));
            }
        });
    }

    private static void ConfigureLogging(
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings,
        string serviceVersion,
        string otlpEndpoint,
        OtlpExportProtocol? otlpProtocol)
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeScopes = true;
            logging.IncludeFormattedMessage = true;
            logging.ParseStateValues = true;

            var resource = ResourceBuilder.CreateDefault();
            ConfigureResource(resource, settings, serviceVersion, builder.Environment.EnvironmentName);
            logging.SetResourceBuilder(resource);
            logging.AddOtlpExporter(otlp => ApplyOtlpOptions(otlp, otlpEndpoint, otlpProtocol));
        });
    }

    private static bool TryConfigureAzureMonitor(
        IServiceCollection services,
        OpenTelemetryBuilder otelBuilder,
        string? connectionString,
        bool enableLiveMetrics)
    {
#if FILESCAN_INCLUDE_AZURE
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        if (services.Any(static d => d.ServiceType == typeof(AzureMonitorRegisteredMarker)))
        {
            return true;
        }

        services.AddSingleton<AzureMonitorRegisteredMarker>();
        otelBuilder.UseAzureMonitor(options =>
        {
            options.ConnectionString = connectionString.Trim();
            options.EnableLiveMetrics = enableLiveMetrics;
        });
        return true;
#else
        _ = services;
        _ = otelBuilder;
        _ = connectionString;
        _ = enableLiveMetrics;
        return false;
#endif
    }

    private static void ApplyOtlpOptions(
        OtlpExporterOptions options,
        string endpoint,
        OtlpExportProtocol? protocol)
    {
        if (Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            options.Endpoint = uri;
        }

        if (protocol.HasValue)
        {
            options.Protocol = protocol.Value;
        }
    }

    private static double ResolveSamplingRatio(
        WebApplicationBuilder builder,
        OpenTelemetrySettings settings)
    {
        var configuredSection = builder.Configuration.GetSection(
            $"{OpenTelemetrySettings.SectionName}:{nameof(OpenTelemetrySettings.SamplingRatio)}");
        if (configuredSection.Exists())
        {
            return Math.Clamp(settings.SamplingRatio, 0.0, 1.0);
        }

        return builder.Environment.IsDevelopment()
            ? 1.0
            : Math.Clamp(settings.SamplingRatio, 0.0, 1.0);
    }

    private static OtlpExportProtocol? ParseOtlpProtocol(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "grpc" => OtlpExportProtocol.Grpc,
            "http/protobuf" or "httpprotobuf" => OtlpExportProtocol.HttpProtobuf,
            _ => null,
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
                WorkerLogMessages.LogOpenTelemetryEnabled(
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

#if FILESCAN_INCLUDE_AZURE
    internal sealed class AzureMonitorRegisteredMarker
    {
        public bool IsRegistered { get; } = true;
    }
#endif
}
