using System;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AdaskoTheBeAsT.FileScan.WebApi;

internal sealed class GlobalFallbackExceptionHandler(
    ILogger<GlobalFallbackExceptionHandler>? logger = null,
    IProblemDetailsService? problemDetailsService = null)
    : IExceptionHandler
{
    private readonly ILogger<GlobalFallbackExceptionHandler> _logger =
        logger ?? NullLogger<GlobalFallbackExceptionHandler>.Instance;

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

        WebApiLogMessages.LogUnhandledException(
            _logger,
            exception,
            LogEntrySanitizer.Sanitize(httpContext.Request.Path.Value));

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        if (problemDetailsService is not null)
        {
            var written = await problemDetailsService.TryWriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = httpContext,
                        ProblemDetails = new ProblemDetails
                        {
                            Status = StatusCodes.Status500InternalServerError,
                            Title = "An unexpected error occurred.",
                            Detail = "An internal error prevented the request from completing.",
                        },
                    })
                .ConfigureAwait(false);
            if (written)
            {
                return true;
            }
        }

        await TypedResults.Problem(
                detail: "An internal error prevented the request from completing.",
                statusCode: StatusCodes.Status500InternalServerError,
                title: "An unexpected error occurred.")
            .ExecuteAsync(httpContext)
            .ConfigureAwait(false);
        return true;
    }
}
