using System;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Worker.Extensions;
using AdaskoTheBeAsT.FileScan.Worker.Hosting;
using AdaskoTheBeAsT.FileScan.Worker.Options;
#if FILESCAN_INCLUDE_ENGINE_YARAX
using AdaskoTheBeAsT.Interop.Execution.Hosting;
using AdaskoTheBeAsT.YaraX.Interop;
#endif
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.Worker;

public class Program
{
    protected Program()
    {
    }

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.WebHost.ConfigureKestrel(static options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Limits.MaxConcurrentConnections = 128;
        });

        var otelInfo = builder.AddOptionalFileScanOpenTelemetry();

        builder.Services.AddOptions<FileScanSpoolOptions>()
            .BindConfiguration(FileScanSpoolOptions.SectionName);

        builder.Services.AddOptions<WorkerPipelineOptions>()
            .BindConfiguration(WorkerPipelineOptions.SectionName);

        builder.Services.AddOptions<FileScanMessagingBridgeOptions>()
            .BindConfiguration(FileScanMessagingBridgeOptions.SectionName);

        builder.Services.AddOptions<WorkerHostOptions>()
            .BindConfiguration(WorkerHostOptions.SectionName)
            .Validate(
                static o => o.UnhealthyBrokerFailureThreshold > 0
                            && o.ShutdownDrainTimeout > TimeSpan.Zero
                            && o.InitialErrorBackoff >= TimeSpan.Zero
                            && o.MaxErrorBackoff >= o.InitialErrorBackoff
                            && o.MinFreeSpoolBytesToReceive >= 0,
                "FileScanWorkerHost configuration contains invalid threshold or timeout values.")
            .ValidateOnStart();

        builder.AddConfiguredScanEngines();
        builder.Services.AddFileScanWorkerPipeline();
        builder.Services.AddConfiguredCloudProviders(builder.Configuration);

        builder.Services.AddSingleton<WorkerConsumerHealthState>();
        builder.Services.AddHostedService<FileScanWorkerConsumerHostedService>();

#if FILESCAN_INCLUDE_ENGINE_YARAX
        var healthChecks = builder.Services.AddHealthChecks()
            .AddCheck<WorkerReadinessHealthCheck>("filescan_worker", tags: ["ready"]);
        if (WorkerHostingExtensions.ResolveEnabledEngines(builder.Configuration).Contains("yarax"))
        {
            healthChecks.AddExecutionWorkerPoolHealthCheck<YaraXScannerSession>("yarax_workers", tags: ["ready"]);
        }
#else
        builder.Services.AddHealthChecks()
            .AddCheck<WorkerReadinessHealthCheck>("filescan_worker", tags: ["ready"]);
#endif

        var app = builder.Build();

        LogStartupDiagnostics(app, otelInfo);

        app.MapWorkerHealthProbes();

        app.Run();
    }

    private static void LogStartupDiagnostics(
        WebApplication app,
        WorkerHostingExtensions.OpenTelemetryActivationInfo otelInfo)
    {
        var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<Program>();
        otelInfo.LogIfEnabled(startupLogger);
        if (app.Configuration.GetSection("FileScanPayloadStores:FileSystem").Exists())
        {
            WorkerLogMessages.LogDeprecatedPayloadStoreConfiguration(
                startupLogger,
                "FileScanPayloadStores:FileSystem",
                "Storage:FileSystem:Stores");
        }
    }
}
