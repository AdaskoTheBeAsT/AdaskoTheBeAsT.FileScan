using System;
using AdaskoTheBeAsT.ClamAV.Client;
using AdaskoTheBeAsT.FileScan.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaskoTheBeAsT.FileScan.Engine.ClamAV;

/// <summary>
/// Dependency injection extensions for registering the ClamAV scan engine.
/// </summary>
public static class ClamAvEngineServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanClamAvEngine(
        this IServiceCollection services,
        Action<ClamAvClientOptions> configureClamAv,
        Action<ClamAvEngineOptions>? configureEngine = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureClamAv);

        services.AddClamAvClient(configureClamAv);
        if (configureEngine is not null)
        {
            services.Configure(configureEngine);
        }
        else
        {
            services.AddOptions<ClamAvEngineOptions>();
        }

        RegisterEngineCore(services);
        return services;
    }

    public static IServiceCollection AddFileScanClamAvEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string clamAvSectionName = ClamAvClientOptions.DefaultSectionName,
        string engineSectionName = ClamAvEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(clamAvSectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineSectionName);

        services.AddClamAvClient(configuration, clamAvSectionName);
        services.AddOptions<ClamAvEngineOptions>().Bind(configuration.GetSection(engineSectionName));

        RegisterEngineCore(services);
        return services;
    }

    private static void RegisterEngineCore(IServiceCollection services)
    {
        services.TryAddSingleton<ClamAvScanEngine>();
        services.TryAddSingleton<IScanEngine>(static sp => sp.GetRequiredService<ClamAvScanEngine>());
        services.AddSingleton(
            new ScanEngineRegistration(
                ClamAvEngineOptions.DefaultEngineName,
                static sp => sp.GetRequiredService<ClamAvScanEngine>()));
    }
}
