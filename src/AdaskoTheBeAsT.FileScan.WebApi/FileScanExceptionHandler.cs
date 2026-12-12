using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;

namespace AdaskoTheBeAsT.FileScan.WebApi;

internal sealed class FileScanExceptionHandler(
    ILogger<FileScanExceptionHandler>? logger = null,
    IProblemDetailsService? problemDetailsService = null)
    : IExceptionHandler
{
    private readonly ILogger<FileScanExceptionHandler> _logger =
        logger ?? NullLogger<FileScanExceptionHandler>.Instance;

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);

        if (httpContext.Response.HasStarted)
        {
            return false;
        }

        var mapped = MapException(exception);
        if (mapped is null)
        {
            return false;
        }

        var (statusCode, title, detail, retryAfterSeconds) = mapped.Value;
        WebApiLogMessages.LogHandledDomainException(
            _logger,
            exception,
            statusCode,
            LogEntrySanitizer.Sanitize(httpContext.Request.Path.Value));

        httpContext.Response.StatusCode = statusCode;
        if (retryAfterSeconds.HasValue)
        {
            httpContext.Response.Headers[HeaderNames.RetryAfter] =
                retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (problemDetailsService is not null)
        {
            var written = await problemDetailsService.TryWriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = httpContext,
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
                return true;
            }
        }

        await TypedResults.Problem(detail: detail, statusCode: statusCode, title: title)
            .ExecuteAsync(httpContext)
            .ConfigureAwait(false);
        return true;
    }

    private static (int StatusCode, string Title, string Detail, int? RetryAfterSeconds)? MapException(
        Exception exception) =>
        MapStorageException(exception)
        ?? exception switch
        {
            ArgumentOutOfRangeException => (
                StatusCodes.Status400BadRequest,
                "Invalid scan options.",
                "One or more requested scan options are outside the allowed range.",
                null),
            FileScanPayloadTooLargeException => (
                StatusCodes.Status413PayloadTooLarge,
                "Payload too large.",
                "Request body exceeds the configured maximum scan size.",
                null),
            FileScanStagingBusyException => (
                StatusCodes.Status503ServiceUnavailable,
                "Scanner staging capacity reached.",
                "The scanner is temporarily at capacity. Retry the request after a short delay.",
                5),
            BadHttpRequestException badHttp when badHttp.StatusCode == StatusCodes.Status413PayloadTooLarge => (
                StatusCodes.Status413PayloadTooLarge,
                "Payload too large.",
                "Request body exceeds the configured maximum scan size.",
                null),
            BadHttpRequestException badHttp when badHttp.StatusCode == StatusCodes.Status415UnsupportedMediaType => (
                StatusCodes.Status415UnsupportedMediaType,
                "Unsupported media type.",
                "The request Content-Type is not supported by this endpoint.",
                null),
            BadHttpRequestException { InnerException: JsonException } or JsonException => (
                StatusCodes.Status400BadRequest,
                "Invalid JSON payload.",
                "The JSON request payload is malformed, exceeds nesting depth, or contains unsupported properties.",
                null),
            BadHttpRequestException badHttp when badHttp.StatusCode == StatusCodes.Status400BadRequest => (
                StatusCodes.Status400BadRequest,
                "Invalid request.",
                "The request payload could not be processed.",
                null),
            InvalidDataException => (
                StatusCodes.Status400BadRequest,
                "Invalid scan payload.",
                "The scan payload stream did not match the declared length or format.",
                null),
            TimeoutException => (
                StatusCodes.Status504GatewayTimeout,
                "Scan timed out.",
                "The scan exceeded the configured timeout.",
                null),
            _ => null,
        };

    private static (int StatusCode, string Title, string Detail, int? RetryAfterSeconds)? MapStorageException(
        Exception exception) =>
        exception switch
        {
            FileScanStoreNotFoundException => (
                StatusCodes.Status400BadRequest,
                "Unknown payload store.",
                "The requested payload store is not configured.",
                null),
            FileScanInvalidObjectKeyException => (
                StatusCodes.Status400BadRequest,
                "Invalid payload object key.",
                "The payload object key is invalid or outside the configured store boundary.",
                null),
            FileScanPayloadNotFoundException => (
                StatusCodes.Status404NotFound,
                "Payload object not found.",
                "The requested payload object was not found.",
                null),
            FileScanPayloadVersionMismatchException => (
                StatusCodes.Status409Conflict,
                "Payload version mismatch.",
                "The payload object version did not match the expected version.",
                null),
            _ => null,
        };
}
