using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public static class FileScanGrpcClientServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanGrpcClient(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = FileScanGrpcClientOptions.SectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddOptions<FileScanGrpcClientOptions>().Bind(configuration.GetSection(sectionName));
        RegisterCore(services);
        return services;
    }

    public static IServiceCollection AddFileScanGrpcClient(
        this IServiceCollection services,
        Action<FileScanGrpcClientOptions> configureOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.AddOptions<FileScanGrpcClientOptions>().Configure(configureOptions);
        RegisterCore(services);
        return services;
    }

    private static void RegisterCore(IServiceCollection services)
    {
        services.TryAddSingleton<IFileScanGrpcAccessTokenProvider, FileScanGrpcEntraTokenProvider>();
        services.TryAddSingleton<IFileScanGrpcScannerClient, FileScanGrpcScannerClient>();
    }
}
