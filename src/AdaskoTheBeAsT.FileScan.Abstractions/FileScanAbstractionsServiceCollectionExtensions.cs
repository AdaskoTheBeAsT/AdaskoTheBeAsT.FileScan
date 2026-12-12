using System;
using System.Collections.Generic;
using System.Linq;
using AdaskoTheBeAsT.Messaging.Abstractions;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public static class FileScanAbstractionsServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanSpooling(
        this IServiceCollection services,
        Action<FileScanSpoolOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var optionsBuilder = services.AddOptions<FileScanSpoolOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        services.TryAddSingleton<FileScanSpoolManager>();
        services.TryAddSingleton<ISpoolCapacityMonitor>(static sp => sp.GetRequiredService<FileScanSpoolManager>());
        return services;
    }

    public static IServiceCollection AddFileScanReferenceScanning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddFileScanSpooling();
        services.TryAddSingleton<IPayloadStoreResolver, PayloadStoreResolver>();
        services.TryAddSingleton<IReferenceScannerService, ReferenceScannerService>();
        return services;
    }

    public static IServiceCollection AddFileScanWorkerPipeline(
        this IServiceCollection services,
        Action<WorkerPipelineOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddFileScanReferenceScanning();
        services.AddMessagingAbstractions();
        services.AddOptions<FileScanMessagingBridgeOptions>();

        var optionsBuilder = services.AddOptions<WorkerPipelineOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        services.TryAddSingleton<IVerdictSinkResolver, VerdictSinkResolver>();
        services.TryAddSingleton<IScanJobProcessor, ScanJobProcessor>();
        return services;
    }

    public static IServiceCollection AddFileScanMessagingBridge(
        this IServiceCollection services,
        Action<FileScanMessagingBridgeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddMessagingAbstractions();
        var optionsBuilder = services.AddOptions<FileScanMessagingBridgeOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        return services;
    }

    public static IServiceCollection AddMessagingScanJobSource(
        this IServiceCollection services,
        IMessageSource messageSource,
        ScanJobSourceMappingOptions? mappingOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(messageSource);

        services.AddSingleton<IScanJobSource>(_ => new MessagingScanJobSource(messageSource, mappingOptions));
        return services;
    }

    public static IServiceCollection AddMessagingVerdictSink(
        this IServiceCollection services,
        IMessagePublisher messagePublisher)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(messagePublisher);

        services.AddSingleton<IVerdictSink>(_ => new MessagingVerdictSink(messagePublisher));
        return services;
    }

    public static IServiceCollection AddStoragePayloadStore(
        this IServiceCollection services,
        IReadStorage storage)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(storage);

        services.AddFileScanReferenceScanning();
        services.AddSingleton<IPayloadStore>(_ => new StoragePayloadStoreAdapter(storage));
        return services;
    }

    public static IServiceCollection AddStorageObjectTagPostScanAction(
        this IServiceCollection services,
        IObjectTagStorage storage,
        StorageObjectTagPostScanActionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(storage);

        services.AddFileScanWorkerPipeline();
        if (options is null
            || options.Enabled)
        {
            services.AddSingleton<IPostScanAction>(_ => new StorageObjectTagPostScanAction(storage, options));
        }

        return services;
    }

    public static IServiceCollection AddStorageObjectTagPostScanAction(
        this IServiceCollection services,
        StorageObjectTagPostScanActionOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddFileScanWorkerPipeline();
        if (!options.Enabled)
        {
            return services;
        }

        if (string.IsNullOrWhiteSpace(options.StoreName))
        {
            throw new ArgumentException(
                "StorageObjectTagPostScanActionOptions.StoreName is required when Enabled is true.",
                nameof(options));
        }

        var targetName = options.StoreName.Trim();
        services.AddSingleton<IPostScanAction>(sp =>
        {
            var tagStorage = sp.GetServices<IObjectTagStorage>()
                                 .Concat(sp.GetServices<IReadStorage>().OfType<IObjectTagStorage>())
                                 .FirstOrDefault(s => string.Equals(
                                     s.StoreName?.Trim(),
                                     targetName,
                                     StringComparison.OrdinalIgnoreCase))
                             ?? throw new InvalidOperationException(
                                 $"No Layer 0 IObjectTagStorage named '{targetName}' is registered for FileScan post-scan tagging.");

            return new StorageObjectTagPostScanAction(tagStorage, options);
        });
        return services;
    }

    public static IServiceCollection AddStorageObjectTagPostScanActions(
        this IServiceCollection services,
        IEnumerable<StorageObjectTagPostScanActionOptions> options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        foreach (var item in options.Where(static o => o is not null))
        {
            services.AddStorageObjectTagPostScanAction(item);
        }

        return services;
    }
}
