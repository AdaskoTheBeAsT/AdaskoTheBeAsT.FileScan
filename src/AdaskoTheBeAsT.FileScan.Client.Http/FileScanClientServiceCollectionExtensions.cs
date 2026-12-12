using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public static class FileScanClientServiceCollectionExtensions
{
    public static IServiceCollection AddFileScanHttpClient(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<HttpStandardResilienceOptions>? configureResilience = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var named = configuration.GetSection(FileScanClientOptions.SectionName);
        var target = named;
        if (!named.GetChildren().Any()
            && configuration is IConfigurationSection section)
        {
            target = section;
        }

        services.Configure<FileScanClientOptions>(target);

        AddClientCore(services, configureResilience);
        return services;
    }

    public static IServiceCollection AddFileScanHttpClient(
        this IServiceCollection services,
        Action<FileScanClientOptions> configureOptions,
        Action<HttpStandardResilienceOptions>? configureResilience = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.Configure(configureOptions);
        AddClientCore(services, configureResilience);
        return services;
    }

    private static void AddClientCore(
        IServiceCollection services,
        Action<HttpStandardResilienceOptions>? configureResilience)
    {
        services.AddOptions<FileScanClientOptions>();
        services.TryAddSingleton<IFileScanAccessTokenProvider, FileScanEntraTokenProvider>();
        services.TryAddTransient<FileScanBearerTokenHandler>();

        var builder = services
            .AddHttpClient<IFileScanScannerClient, FileScanScannerClient>(ConfigureHttpClient)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler)
            .AddHttpMessageHandler<FileScanBearerTokenHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        builder.AddStandardResilienceHandler()
            .Configure((
                resilienceOptions,
                sp) =>
            {
                var clientOptions = sp.GetRequiredService<IOptionsMonitor<FileScanClientOptions>>().CurrentValue;
                var attemptTimeout =
                    clientOptions.Timeout > TimeSpan.Zero ? clientOptions.Timeout : TimeSpan.FromSeconds(60);
                var totalTimeout = TimeSpan.FromTicks(
                    Math.Max(attemptTimeout.Ticks * 2, attemptTimeout.Ticks + TimeSpan.FromSeconds(30).Ticks));

                resilienceOptions.AttemptTimeout.Timeout = attemptTimeout;
                resilienceOptions.TotalRequestTimeout.Timeout = totalTimeout;
                resilienceOptions.CircuitBreaker.SamplingDuration = TimeSpan.FromTicks(
                    Math.Max(attemptTimeout.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));

                var defaultShouldHandle = resilienceOptions.Retry.ShouldHandle;
                var maxRetryBytes = clientOptions.MaxRetryableContentBytes;
                resilienceOptions.Retry.ShouldHandle = async args =>
                {
                    if (!FileScanHttpRequestOptions.CanSafelyRetry(
                            args.Outcome.Result?.RequestMessage ?? args.Context.GetRequestMessage(),
                            maxRetryBytes))
                    {
                        return false;
                    }

                    return await defaultShouldHandle(args).ConfigureAwait(false);
                };
                configureResilience?.Invoke(resilienceOptions);
            });
    }

    private static void ConfigureHttpClient(
        IServiceProvider serviceProvider,
        HttpClient httpClient)
    {
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<FileScanClientOptions>>().CurrentValue;
        if (!string.IsNullOrWhiteSpace(options.Url))
        {
            var normalized = $"{options.Url.TrimEnd('/')}/";
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var baseUri)
                || (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Configured FileScanClient Url '{options.Url}' is not a valid HTTP/HTTPS absolute URI.");
            }

            httpClient.BaseAddress = baseUri;
        }

        var attemptTimeout = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(60);
        var totalTimeout = TimeSpan.FromTicks(
            Math.Max(attemptTimeout.Ticks * 2, attemptTimeout.Ticks + TimeSpan.FromSeconds(30).Ticks));
        httpClient.Timeout = totalTimeout + TimeSpan.FromSeconds(5);
    }

    private static SocketsHttpHandler CreatePrimaryHandler(IServiceProvider serviceProvider)
    {
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<FileScanClientOptions>>().CurrentValue;
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = options.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = options.PooledConnectionIdleTimeout,
            ConnectTimeout = options.ConnectTimeout,
        };
    }
}
