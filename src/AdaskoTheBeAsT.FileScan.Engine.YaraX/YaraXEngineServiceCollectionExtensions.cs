using System;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.YaraX.Interop;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX;

/// <summary>
/// Dependency injection extensions for registering the in-process YARA-X scan engine.
/// </summary>
public static class YaraXEngineServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanYaraXEngine(
        this IServiceCollection services,
        Action<YaraXConfiguration>? configureYaraX = null,
        Action<YaraXEngineOptions>? configureEngine = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddYaraXInterop(configureYaraX);
        if (configureEngine is not null)
        {
            services.Configure(configureEngine);
        }
        else
        {
            services.AddOptions<YaraXEngineOptions>();
        }

        RegisterEngineCore(services);
        return services;
    }

    public static IServiceCollection AddFileScanYaraXEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string yaraXSectionName = nameof(YaraX),
        string engineSectionName = YaraXEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(yaraXSectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineSectionName);

        services.AddYaraXInterop(options => configuration.GetSection(yaraXSectionName).Bind(options));
        services.AddOptions<YaraXEngineOptions>().Bind(configuration.GetSection(engineSectionName));

        RegisterEngineCore(services);
        return services;
    }

    private static void RegisterEngineCore(IServiceCollection services)
    {
        services.TryAddSingleton<YaraXScanEngine>();
        services.TryAddSingleton<IScanEngine>(static sp => sp.GetRequiredService<YaraXScanEngine>());
        services.AddSingleton(
            new ScanEngineRegistration(
                YaraXEngineOptions.DefaultEngineName,
                static sp => sp.GetRequiredService<YaraXScanEngine>()));
        services.TryAddSingleton<ISpoolCapacityMonitor>(static sp =>
            new YaraXSpoolCapacityMonitorAdapter(sp.GetRequiredService<IYaraXSpoolCapacityMonitor>()));
    }
}
