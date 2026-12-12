using System;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.WebApi.Endpoints;
using AdaskoTheBeAsT.FileScan.WebApi.Extensions;
using AdaskoTheBeAsT.FileScan.WebApi.Hosting;
using AdaskoTheBeAsT.FileScan.WebApi.Middleware;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using AdaskoTheBeAsT.Storage.FileSystem;
#if FILESCAN_INCLUDE_ENGINE_YARAX
using AdaskoTheBeAsT.Interop.Execution.AspNetCore;
using AdaskoTheBeAsT.Interop.Execution.Hosting;
using AdaskoTheBeAsT.YaraX.Interop;
#endif
using Asp.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.WebApi;

public class Program
{
    protected Program()
    {
    }

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.ConfigureFileScanKestrel();
        var forwardedHeadersSettings = builder.AddFileScanForwardedHeaders();
        var corsSettings = builder.AddFileScanCors();
        var authSettings = builder.AddFileScanAuthenticationAndAuthorization();

        builder.Services.AddDistributedMemoryCache();

        var openApiSettings = builder.AddFileScanOpenApi();
        var rateLimiterSettings = builder.AddFileScanRateLimiting();
        var otelInfo = builder.AddOptionalFileScanOpenTelemetry();

        var httpsSettings = new HttpsSettings();
        builder.Configuration.GetSection(HttpsSettings.SectionName).Bind(httpsSettings);

        ConfigureJsonAndProblemDetails(builder);
        ConfigureTimeoutsAndVersioning(builder);
        ConfigureScanServicesAndHealthChecks(builder);

        var grpcSettings = builder.AddFileScanGrpc();

        var app = builder.Build();

        ConfigureMiddlewarePipeline(
            app,
            forwardedHeadersSettings,
            corsSettings,
            authSettings,
            httpsSettings,
            rateLimiterSettings,
            openApiSettings,
            grpcSettings,
            otelInfo);

        app.Run();
    }

    private static void ConfigureScanServicesAndHealthChecks(WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<FileScanWebApiOptions>()
            .BindConfiguration(FileScanWebApiOptions.SectionName);
        builder.Services.AddOptions<FileScanSpoolOptions>()
            .BindConfiguration(FileScanSpoolOptions.SectionName);

        builder.Services.AddExceptionHandler<FileScanExceptionHandler>();
#if FILESCAN_INCLUDE_ENGINE_YARAX
        builder.Services.AddExecutionExceptionHandler();
#endif
        builder.Services.AddExceptionHandler<GlobalFallbackExceptionHandler>();

        var enabledEngines = builder.AddConfiguredScanEngines();
        builder.Services.AddFileScanReferenceScanning();
        builder.Services.AddStorageFileSystem(builder.Configuration);
        builder.Services.AddStorageFileSystem(builder.Configuration, "FileScanPayloadStores:FileSystem");

        var healthChecks = builder.Services.AddHealthChecks()
            .AddCheck<FileScanEngineReadinessHealthCheck>("filescan_engines", tags: ["ready"]);
#if FILESCAN_INCLUDE_ENGINE_YARAX
        if (enabledEngines.Contains("yarax"))
        {
            healthChecks.AddExecutionWorkerPoolHealthCheck<YaraXScannerSession>("yarax_workers", tags: ["ready"]);
        }
#else
        _ = enabledEngines;
        _ = healthChecks;
#endif
    }

    private static void ConfigureJsonAndProblemDetails(WebApplicationBuilder builder)
    {
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.MaxDepth = 16;

            var strictContext = new FileScanJsonSerializerContext(
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true,
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                    MaxDepth = 16,
                });
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, strictContext);
        });

        builder.Services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                var currentTraceId = Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
                if (!string.IsNullOrWhiteSpace(currentTraceId))
                {
                    context.ProblemDetails.Extensions["traceId"] = currentTraceId;
                }

                if (context.HttpContext.Items.TryGetValue(FileScanAuthConstants.CorrelationIdItemKey, out var corr)
                    && corr is string currentCorrelationId
                    && !string.IsNullOrWhiteSpace(currentCorrelationId))
                {
                    context.ProblemDetails.Extensions["correlationId"] = currentCorrelationId;
                }
            };
        });
    }

    private static void ConfigureTimeoutsAndVersioning(WebApplicationBuilder builder)
    {
        var requestBaseTimeout = builder.Configuration.GetValue<int?>(
                                     $"{FileScanWebApiOptions.SectionName}:{nameof(FileScanWebApiOptions.DefaultRequestTimeoutSeconds)}")
                                 ?? 30;
        var requestTimeoutSeconds = Math.Clamp(requestBaseTimeout + 5, 5, 600);

        builder.Services.AddRequestTimeouts(options =>
        {
            options.DefaultPolicy = new RequestTimeoutPolicy
            {
                Timeout = TimeSpan.FromSeconds(requestTimeoutSeconds),
                TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
            };
        });

        builder.Services.AddApiVersioning(options =>
        {
            options.ReportApiVersions = true;
            options.ApiVersionReader = new UrlSegmentApiVersionReader();
        });
    }

#pragma warning disable S107 // Startup composition helper forwards all strongly-typed settings sections to middleware registration.
    private static void ConfigureMiddlewarePipeline(
        WebApplication app,
        ForwardedHeadersSettings forwardedHeadersSettings,
        CorsSettings corsSettings,
        AuthenticationSettings authSettings,
        HttpsSettings httpsSettings,
        RateLimiterSettings rateLimiterSettings,
        OpenApiSettings openApiSettings,
        GrpcSettings grpcSettings,
        OpenTelemetryExtensions.OpenTelemetryActivationInfo otelInfo)
    {
        var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<Program>();
        if (!authSettings.Enabled)
        {
            WebApiLogMessages.LogDevelopmentAuthenticationDisabled(startupLogger);
        }

        otelInfo.LogIfEnabled(startupLogger);
        if (app.Configuration.GetSection("FileScanPayloadStores:FileSystem").Exists())
        {
            WebApiLogMessages.LogDeprecatedPayloadStoreConfiguration(
                startupLogger,
                "FileScanPayloadStores:FileSystem",
                "Storage:FileSystem:Stores");
        }

        ConfigureEdgeMiddleware(app, forwardedHeadersSettings, httpsSettings, corsSettings);
        ConfigureSecurityAndEndpointMiddleware(app, authSettings, rateLimiterSettings, openApiSettings, grpcSettings);
    }
#pragma warning restore S107

    private static void ConfigureEdgeMiddleware(
        WebApplication app,
        ForwardedHeadersSettings forwardedHeadersSettings,
        HttpsSettings httpsSettings,
        CorsSettings corsSettings)
    {
        if (forwardedHeadersSettings.Enabled)
        {
            app.UseForwardedHeaders();
        }

        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        if (httpsSettings.EnableHsts)
        {
            app.UseHsts();
        }

        if (httpsSettings.EnableHttpsRedirection)
        {
            app.UseHttpsRedirection();
        }

        app.UseSecurityHeaders(SecurityHeadersExtensions.BuildApiSecurityHeaderPolicy(httpsSettings));
        app.UseMiddleware<ApiNoCacheMiddleware>();
        app.UseRequestTimeouts();
        app.UseRouting();

        if (corsSettings.Enabled)
        {
            app.UseCors(FileScanAuthConstants.CorsPolicyName);
        }
    }

    private static void ConfigureSecurityAndEndpointMiddleware(
        WebApplication app,
        AuthenticationSettings authSettings,
        RateLimiterSettings rateLimiterSettings,
        OpenApiSettings openApiSettings,
        GrpcSettings grpcSettings)
    {
        if (authSettings.Enabled)
        {
            app.UseAuthentication();
            if (authSettings.EnableTokenBlacklist)
            {
                app.UseMiddleware<TokenBlacklistMiddleware>();
            }
        }

        app.UseMiddleware<CallerIdentityMiddleware>();

        if (rateLimiterSettings.Enabled)
        {
            app.UseRateLimiter();
        }

        app.UseAuthorization();
        app.UseMiddleware<EndpointSecurityLimitsMiddleware>();

        app.MapFileScanOpenApi(openApiSettings, authSettings);
        app.MapFileScanHealthProbes();
        app.MapFileScanEndpoints();
        if (grpcSettings.Enabled)
        {
            app.MapFileScanGrpcEndpoints();
        }
    }
}
