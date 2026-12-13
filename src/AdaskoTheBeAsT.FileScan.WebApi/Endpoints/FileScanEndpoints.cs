using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.WebApi.Hosting;
using AdaskoTheBeAsT.FileScan.WebApi.Middleware;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
#if FILESCAN_INCLUDE_ENGINE_YARAX
using AdaskoTheBeAsT.Interop.Execution.AspNetCore;
#endif
using Asp.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.WebApi.Endpoints;

public static class FileScanEndpoints
{
    private const string JsonContentType = "application/json";

    public static IEndpointRouteBuilder MapFileScanHealthProbes(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapHealthChecks(
                "/health/live",
                new HealthCheckOptions
                {
                    Predicate = static _ => false,
                    ResponseWriter = WriteMinimalHealthResponseAsync,
                })
            .AllowAnonymous();

        endpoints.MapHealthChecks(
                "/health/ready",
                new HealthCheckOptions
                {
                    Predicate = static check => check.Tags.Contains("ready"),
                    ResponseWriter = WriteMinimalHealthResponseAsync,
                })
            .AllowAnonymous();

        return endpoints;
    }

    public static IEndpointRouteBuilder MapFileScanEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var apiVersionSet = endpoints
            .NewApiVersionSet()
            .HasApiVersion(new ApiVersion(1, 0))
            .ReportApiVersions()
            .Build();

        var versionedApi = endpoints
            .MapGroup("/api/v{version:apiVersion}")
            .WithApiVersionSet(apiVersionSet);

        var scanGroup = versionedApi
            .MapGroup("/filescan")
            .RequireAuthorization(FileScanAuthConstants.ScanPolicy)
            .RequireRateLimiting(FileScanAuthConstants.ScanRateLimitPolicy);

        MapScanEndpoints(scanGroup);

        var adminGroup = versionedApi
            .MapGroup("/filescan")
            .RequireAuthorization(FileScanAuthConstants.AdminPolicy)
            .RequireRateLimiting(FileScanAuthConstants.AdminRateLimitPolicy);

        MapAdminEndpoints(adminGroup);
        return endpoints;
    }

    private static void MapScanEndpoints(RouteGroupBuilder scanGroup)
    {
        scanGroup.MapGet("/engines/status", HandleGetEnginesStatusAsync)
            .Produces<EnginesStatusResponse>()
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        scanGroup.MapPost("/scan", HandleScanStreamAsync)
            .WithMetadata(new FileScanEndpointBodyLimitMetadata(FileScanEndpointBodyLimitKind.StreamScan))
            .WithMetadata(new RequiredContentTypeMetadata("application/octet-stream"))
            .Accepts<byte[]>("application/octet-stream")
            .Produces<ScanResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        scanGroup.MapPost("/scan/bytes", HandleScanBytesAsync)
            .WithMetadata(new FileScanEndpointBodyLimitMetadata(FileScanEndpointBodyLimitKind.JsonScan))
            .WithMetadata(new RequiredContentTypeMetadata(JsonContentType))
            .Accepts<ScanBytesRequest>(JsonContentType)
            .Produces<ScanResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        scanGroup.MapPost("/scan/reference", HandleScanReferenceAsync)
            .WithMetadata(new RequiredContentTypeMetadata(JsonContentType))
            .Accepts<ScanReferenceRequest>(JsonContentType)
            .Produces<ReferenceScanResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static void MapAdminEndpoints(RouteGroupBuilder adminGroup)
    {
#if !FILESCAN_INCLUDE_ENGINE_YARAX && !FILESCAN_INCLUDE_ENGINE_CLAMAV
        _ = adminGroup;
#endif
#if FILESCAN_INCLUDE_ENGINE_YARAX
        adminGroup.MapPost("/engines/yarax/reload", HandleReloadYaraXAsync)
            .Produces<ScanEngineHealth>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .WithExecutionExceptionHandling("YARA-X engine unavailable.");
#endif

#if FILESCAN_INCLUDE_ENGINE_CLAMAV
        adminGroup.MapPost("/engines/clamav/reload", HandleReloadClamAvAsync)
            .Produces<ScanEngineHealth>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
#endif
    }

    private static async Task<Ok<EnginesStatusResponse>> HandleGetEnginesStatusAsync(
        IServiceProvider serviceProvider,
        IEnumerable<ScanEngineRegistration> registrations,
        IScanEngine scanEngine,
        CancellationToken cancellationToken)
    {
        var timeProvider = serviceProvider.GetService<TimeProvider>();
        var status = await FileScanEngineReadinessHealthCheck
            .CollectEnginesStatusAsync(serviceProvider, registrations, scanEngine, timeProvider, cancellationToken)
            .ConfigureAwait(false);
        return TypedResults.Ok(status);
    }

#if FILESCAN_INCLUDE_ENGINE_YARAX
    private static Task<Results<Ok<ScanEngineHealth>, ProblemHttpResult>> HandleReloadYaraXAsync(
        IServiceProvider serviceProvider,
        IEnumerable<ScanEngineRegistration> registrations,
        CancellationToken cancellationToken) =>
        HandleReloadEngineAsync(
            engineName: "yarax",
            displayName: "YARA-X",
            serviceProvider,
            registrations,
            cancellationToken);
#endif

#if FILESCAN_INCLUDE_ENGINE_CLAMAV
    private static Task<Results<Ok<ScanEngineHealth>, ProblemHttpResult>> HandleReloadClamAvAsync(
        IServiceProvider serviceProvider,
        IEnumerable<ScanEngineRegistration> registrations,
        CancellationToken cancellationToken) =>
        HandleReloadEngineAsync(
            engineName: "clamav",
            displayName: nameof(ClamAV),
            serviceProvider,
            registrations,
            cancellationToken);
#endif

#if FILESCAN_INCLUDE_ENGINE_YARAX || FILESCAN_INCLUDE_ENGINE_CLAMAV
    private static async Task<Results<Ok<ScanEngineHealth>, ProblemHttpResult>> HandleReloadEngineAsync(
        string engineName,
        string displayName,
        IServiceProvider serviceProvider,
        IEnumerable<ScanEngineRegistration> registrations,
        CancellationToken cancellationToken)
    {
        var registration = registrations.FirstOrDefault(r => string.Equals(
            r.EngineName,
            engineName,
            StringComparison.OrdinalIgnoreCase));
        if (registration is null)
        {
            return TypedResults.Problem(
                detail: $"{displayName} engine is not enabled on this FileScan.WebApi instance.",
                statusCode: StatusCodes.Status409Conflict,
                title: $"{displayName} engine is not active.");
        }

        var engine = registration.ResolveEngine(serviceProvider);
        if (engine is not IReloadableScanEngine reloadable)
        {
            return TypedResults.Problem(
                detail: $"{displayName} engine does not support live reload.",
                statusCode: StatusCodes.Status409Conflict,
                title: $"{displayName} reload unsupported.");
        }

        var health = await reloadable.ReloadAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(health);
    }
#endif

#pragma warning disable S107 // Minimal API endpoint handler binds DI services and optional query parameters directly.
    private static async Task<Results<Ok<ScanResponse>, ProblemHttpResult>> HandleScanStreamAsync(
        HttpRequest request,
        IScanEngine scanEngine,
        IOptions<FileScanWebApiOptions> configOptions,
        bool? includeTags,
        bool? includeMetadata,
        bool? includePatterns,
        bool? fastScan,
        int? timeoutSeconds,
        int? maxMatchesPerPattern,
        CancellationToken cancellationToken)
    {
        var scanOptions = BuildScanOptions(
            includeTags,
            includeMetadata,
            includePatterns,
            fastScan,
            timeoutSeconds,
            maxMatchesPerPattern);

        var validationError = ValidateScanOptions(scanOptions, configOptions.Value);
        if (validationError is not null)
        {
            return validationError;
        }

        var result = await scanEngine
            .ScanStreamAsync(request.Body, request.ContentLength, scanOptions, cancellationToken)
            .ConfigureAwait(false);
        return TypedResults.Ok(FileScanScanResponseFactory.ToScanResponse(result));
    }
#pragma warning restore S107

    private static async Task<Results<Ok<ScanResponse>, ProblemHttpResult>> HandleScanBytesAsync(
        ScanBytesRequest request,
        IScanEngine scanEngine,
        IOptions<FileScanWebApiOptions> configOptions,
        CancellationToken cancellationToken)
    {
        var config = configOptions.Value;
        var maxJsonBytes = Math.Min(config.EffectiveMaxJsonScanBytes, scanEngine.MaximumFileBytes);
        if (request.Data.LongLength > maxJsonBytes)
        {
            return TypedResults.Problem(
                detail:
                "JSON scan payload exceeds MaxJsonScanBytes. Use POST /api/v1/filescan/scan with application/octet-stream for larger payloads.",
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload too large.");
        }

        var validationError = ValidateScanOptions(request.Options, config);
        if (validationError is not null)
        {
            return validationError;
        }

        var memoryStream = new MemoryStream(request.Data, writable: false);
        await using var streamLease = memoryStream.ConfigureAwait(false);
        var result = await scanEngine
            .ScanStreamAsync(memoryStream, request.Data.LongLength, request.Options, cancellationToken)
            .ConfigureAwait(false);
        return TypedResults.Ok(FileScanScanResponseFactory.ToScanResponse(result));
    }

    private static async Task<Results<Ok<ReferenceScanResult>, ProblemHttpResult>> HandleScanReferenceAsync(
        ScanReferenceRequest request,
        IReferenceScannerService referenceScanner,
        IOptions<FileScanWebApiOptions> configOptions,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateScanOptions(request.Options, configOptions.Value);
        if (validationError is not null)
        {
            return validationError;
        }

        var result = await referenceScanner
            .ScanReferenceAsync(request, cancellationToken)
            .ConfigureAwait(false);
        return TypedResults.Ok(result);
    }

    private static ProblemHttpResult? ValidateScanOptions(
        ScanEngineOptions? options,
        FileScanWebApiOptions config)
    {
        var detail = FileScanScanOptionsValidator.Validate(options, config);
        return detail is null
            ? null
            : TypedResults.Problem(
                detail: detail,
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid scan options.");
    }

    private static ScanEngineOptions? BuildScanOptions(
        bool? includeTags,
        bool? includeMetadata,
        bool? includePatterns,
        bool? fastScan,
        int? timeoutSeconds,
        int? maxMatchesPerPattern)
    {
        if (!includeTags.HasValue
            && !includeMetadata.HasValue
            && !includePatterns.HasValue
            && !fastScan.HasValue
            && !timeoutSeconds.HasValue
            && !maxMatchesPerPattern.HasValue)
        {
            return null;
        }

        return new ScanEngineOptions
        {
            IncludeTags = includeTags,
            IncludeMetadata = includeMetadata,
            IncludePatterns = includePatterns,
            FastScan = fastScan,
            TimeoutSeconds = timeoutSeconds,
            MaxMatchesPerPattern = maxMatchesPerPattern,
        };
    }

    private static Task WriteMinimalHealthResponseAsync(
        HttpContext context,
        HealthReport report)
    {
        context.Response.ContentType = "text/plain; charset=utf-8";
        var statusText = report.Status switch
        {
            HealthStatus.Healthy => "Healthy",
            HealthStatus.Degraded => "Degraded",
            _ => "Unhealthy",
        };
        return context.Response.WriteAsync(statusText, Encoding.UTF8, context.RequestAborted);
    }
}
