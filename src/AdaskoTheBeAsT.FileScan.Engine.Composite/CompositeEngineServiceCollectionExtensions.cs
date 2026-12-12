using System;
using System.Collections.Generic;
using System.Linq;
using AdaskoTheBeAsT.FileScan.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Engine.Composite;

/// <summary>
/// Dependency injection extensions for composing multiple registered <see cref="ScanEngineRegistration"/> leaf engines
/// into a single parallel <see cref="CompositeScanEngine"/>.
/// </summary>
public static class CompositeEngineServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanCompositeEngine(
        this IServiceCollection services,
        Action<CompositeEngineOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (configure is not null)
        {
            services.Configure(configure);
        }
        else
        {
            services.AddOptions<CompositeEngineOptions>();
        }

        RegisterCompositeResolver(services);
        return services;
    }

    public static IServiceCollection AddFileScanCompositeEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = CompositeEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddOptions<CompositeEngineOptions>().Bind(configuration.GetSection(sectionName));
        RegisterCompositeResolver(services);
        return services;
    }

    private static void RegisterCompositeResolver(IServiceCollection services)
    {
        services.TryAddSingleton<FileScanSpoolManager>();
        services.Replace(
            ServiceDescriptor.Singleton<IScanEngine>(static sp =>
            {
                var registrations = sp.GetServices<ScanEngineRegistration>().ToList();
                if (registrations.Count == 0)
                {
                    throw new InvalidOperationException(
                        "No FileScan engines are registered. Register at least one engine (for example AddFileScanYaraXEngine, AddFileScanYaraXRemoteEngine, or AddFileScanClamAvEngine) before calling AddFileScanCompositeEngine.");
                }

                var engines = new List<IScanEngine>(registrations.Count);
                foreach (var reg in registrations)
                {
                    engines.Add(reg.ResolveEngine(sp));
                }

                if (engines.Count == 1)
                {
                    return engines[0];
                }

                return new CompositeScanEngine(
                    engines,
                    sp.GetService<FileScanSpoolManager>(),
                    sp.GetService<IOptions<CompositeEngineOptions>>(),
                    sp.GetService<TimeProvider>());
            }));
    }
}
