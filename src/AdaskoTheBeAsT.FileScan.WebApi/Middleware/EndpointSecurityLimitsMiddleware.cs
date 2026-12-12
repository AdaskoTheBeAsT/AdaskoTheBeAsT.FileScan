using System;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AdaskoTheBeAsT.FileScan.WebApi.Middleware;

internal sealed class EndpointSecurityLimitsMiddleware(
    RequestDelegate next,
    IOptions<FileScanWebApiOptions> webApiOptions,
    IProblemDetailsService? problemDetailsService = null)
{
    private const long JsonFramingOverheadBytes = 16L * 1024L;

    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    private readonly FileScanWebApiOptions _config =
        (webApiOptions ?? throw new ArgumentNullException(nameof(webApiOptions))).Value;

    public static long ComputeMaxJsonRequestBodyBytes(FileScanWebApiOptions config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var effectiveMaxJsonBytes = config.EffectiveMaxJsonScanBytes;
        var base64Length = ((effectiveMaxJsonBytes + 2L) / 3L) * 4L;
        return base64Length + JsonFramingOverheadBytes;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var endpoint = context.GetEndpoint();
        if (endpoint is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var requiredContentType = endpoint.Metadata.GetMetadata<RequiredContentTypeMetadata>();
        if (requiredContentType is not null
            && !HasMatchingMediaType(context.Request, requiredContentType.RequiredMediaType))
        {
            await WriteProblemAsync(
                    context,
                    problemDetailsService,
                    StatusCodes.Status415UnsupportedMediaType,
                    "Unsupported media type.",
                    $"This endpoint requires Content-Type '{requiredContentType.RequiredMediaType}'.")
                .ConfigureAwait(false);
            return;
        }

        var bodyLimitMetadata = endpoint.Metadata.GetMetadata<FileScanEndpointBodyLimitMetadata>();
        if (bodyLimitMetadata is not null)
        {
            var maxBodyBytes = bodyLimitMetadata.Kind switch
            {
                FileScanEndpointBodyLimitKind.StreamScan => _config.MaxFileBytes,
                FileScanEndpointBodyLimitKind.JsonScan => ComputeMaxJsonRequestBodyBytes(_config),
                _ => _config.MaxFileBytes,
            };

            var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySizeFeature is { IsReadOnly: false })
            {
                bodySizeFeature.MaxRequestBodySize = maxBodyBytes;
            }

            if (context.Request.ContentLength > maxBodyBytes)
            {
                var detail = bodyLimitMetadata.Kind == FileScanEndpointBodyLimitKind.JsonScan
                    ? "JSON scan payload exceeds MaxJsonScanBytes. Use POST /api/v1/filescan/scan with application/octet-stream for larger payloads."
                    : "Request body exceeds the configured maximum scan size.";
                await WriteProblemAsync(
                        context,
                        problemDetailsService,
                        StatusCodes.Status413PayloadTooLarge,
                        "Payload too large.",
                        detail)
                    .ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool HasMatchingMediaType(
        HttpRequest request,
        string expectedMediaType)
    {
        var rawContentType = request.ContentType;
        if (string.IsNullOrWhiteSpace(rawContentType))
        {
            return false;
        }

        if (!MediaTypeHeaderValue.TryParse(rawContentType, out var parsed)
            || !parsed.MediaType.HasValue)
        {
            return false;
        }

        return string.Equals(parsed.MediaType.Value, expectedMediaType, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        IProblemDetailsService? service,
        int statusCode,
        string title,
        string detail)
    {
        context.Response.StatusCode = statusCode;
        if (service is not null)
        {
            var written = await service.TryWriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = context,
                        ProblemDetails = new ProblemDetails
                        {
                            Status = statusCode,
                            Title = title,
                            Detail = detail,
                        },
                    })
                .ConfigureAwait(false);
            if (written)
            {
                return;
            }
        }

        await TypedResults.Problem(detail: detail, statusCode: statusCode, title: title)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }
}
