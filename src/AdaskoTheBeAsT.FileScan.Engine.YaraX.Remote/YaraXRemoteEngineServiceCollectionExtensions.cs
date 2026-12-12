using System;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.YaraX.Client.Grpc;
using AdaskoTheBeAsT.YaraX.Client.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;

/// <summary>
/// Dependency injection extensions for registering the remote YARA-X scan engine (HTTP or gRPC).
/// </summary>
public static class YaraXRemoteEngineServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanYaraXRemoteHttpEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string clientSectionName = YaraXClientOptions.SectionName,
        string engineSectionName = YaraXRemoteEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineSectionName);

        services.AddYaraXHttpClient(clientSectionName, configuration);
        services.AddOptions<YaraXRemoteEngineOptions>()
            .Bind(configuration.GetSection(engineSectionName))
            .Configure(static opts => opts.Transport = YaraXRemoteTransport.Http);

        RegisterRemoteEngine(services, YaraXRemoteTransport.Http);
        return services;
    }

    public static IServiceCollection AddFileScanYaraXRemoteHttpEngine(
        this IServiceCollection services,
        Action<YaraXClientOptions> configureClient,
        Action<YaraXRemoteEngineOptions>? configureEngine = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureClient);

        services.AddYaraXHttpClient(configureClient);
        services.AddOptions<YaraXRemoteEngineOptions>()
            .Configure(opts =>
            {
                opts.Transport = YaraXRemoteTransport.Http;
                configureEngine?.Invoke(opts);
            });

        RegisterRemoteEngine(services, YaraXRemoteTransport.Http);
        return services;
    }

    public static IServiceCollection AddFileScanYaraXRemoteGrpcEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string clientSectionName = YaraXGrpcClientOptions.SectionName,
        string engineSectionName = YaraXRemoteEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineSectionName);

        services.AddYaraXGrpcClient(clientSectionName, configuration);
        services.AddOptions<YaraXRemoteEngineOptions>()
            .Bind(configuration.GetSection(engineSectionName))
            .Configure(static opts => opts.Transport = YaraXRemoteTransport.Grpc);

        RegisterRemoteEngine(services, YaraXRemoteTransport.Grpc);
        return services;
    }

    public static IServiceCollection AddFileScanYaraXRemoteGrpcEngine(
        this IServiceCollection services,
        Action<YaraXGrpcClientOptions> configureClient,
        Action<YaraXRemoteEngineOptions>? configureEngine = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureClient);

        services.AddYaraXGrpcClient(configureClient);
        services.AddOptions<YaraXRemoteEngineOptions>()
            .Configure(opts =>
            {
                opts.Transport = YaraXRemoteTransport.Grpc;
                configureEngine?.Invoke(opts);
            });

        RegisterRemoteEngine(services, YaraXRemoteTransport.Grpc);
        return services;
    }

    public static IServiceCollection AddFileScanYaraXRemoteEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string engineSectionName = YaraXRemoteEngineOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineSectionName);

        var options = new YaraXRemoteEngineOptions();
        configuration.GetSection(engineSectionName).Bind(options);
        return options.Transport == YaraXRemoteTransport.Http
            ? services.AddFileScanYaraXRemoteHttpEngine(configuration, engineSectionName: engineSectionName)
            : services.AddFileScanYaraXRemoteGrpcEngine(configuration, engineSectionName: engineSectionName);
    }

    private static void RegisterRemoteEngine(
        IServiceCollection services,
        YaraXRemoteTransport transport)
    {
        services.TryAddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<YaraXRemoteEngineOptions>>();
            var timeProvider = sp.GetService<TimeProvider>();
            return transport == YaraXRemoteTransport.Grpc
                ? new YaraXRemoteScanEngine(sp.GetRequiredService<IYaraXGrpcScannerClient>(), opts, timeProvider)
                : new YaraXRemoteScanEngine(sp.GetRequiredService<IYaraXScannerClient>(), opts, timeProvider);
        });
        services.TryAddSingleton<IScanEngine>(static sp => sp.GetRequiredService<YaraXRemoteScanEngine>());
        services.AddSingleton(
            new ScanEngineRegistration(
                YaraXRemoteEngineOptions.DefaultEngineName,
                static sp => sp.GetRequiredService<YaraXRemoteScanEngine>()));
    }
}
