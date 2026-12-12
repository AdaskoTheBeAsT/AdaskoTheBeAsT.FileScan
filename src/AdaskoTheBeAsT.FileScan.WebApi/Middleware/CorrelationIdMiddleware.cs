using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.WebApi.Middleware;

internal sealed partial class CorrelationIdMiddleware(
    RequestDelegate next,
    ILogger<CorrelationIdMiddleware> logger)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    private readonly ILogger<CorrelationIdMiddleware> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    [GeneratedRegex(
        "^[A-Za-z0-9._-]{1,64}$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex CorrelationIdPattern { get; }

    public static string ResolveSafeCorrelationId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Request.Headers.TryGetValue(FileScanAuthConstants.CorrelationIdHeaderName, out var headerValues))
        {
            var candidate = headerValues.ToString().Trim();
            if (IsValidCorrelationId(candidate))
            {
                return candidate;
            }
        }

        var baggageCandidate = Activity.Current?.GetBaggageItem("correlation.id");
        if (IsValidCorrelationId(baggageCandidate))
        {
            return baggageCandidate!;
        }

        var traceId = Activity.Current?.TraceId.ToString();
        if (IsValidCorrelationId(traceId)
            && !string.Equals(traceId, "00000000000000000000000000000000", StringComparison.Ordinal))
        {
            return traceId!;
        }

        return Guid.NewGuid().ToString("D");
    }

    public static bool IsValidCorrelationId(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 64
        && CorrelationIdPattern.IsMatch(value);

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var correlationId = ResolveSafeCorrelationId(context);
        context.Items[FileScanAuthConstants.CorrelationIdItemKey] = correlationId;

        var activity = Activity.Current;
        if (activity is not null)
        {
            activity.SetBaggage("correlation.id", correlationId);
            activity.SetTag("correlation.id", correlationId);
        }

        context.Response.OnStarting(
            static state =>
            {
                var (httpContext, id) = ((HttpContext, string))state;
                httpContext.Response.Headers[FileScanAuthConstants.CorrelationIdHeaderName] = id;
                return Task.CompletedTask;
            },
            (context, correlationId));

        using var scope = _logger.BeginScope(
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["CorrelationId"] = correlationId,
            });

        await _next(context).ConfigureAwait(false);
    }
}
