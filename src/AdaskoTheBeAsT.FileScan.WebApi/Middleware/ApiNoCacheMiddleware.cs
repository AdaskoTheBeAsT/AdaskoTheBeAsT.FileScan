using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace AdaskoTheBeAsT.FileScan.WebApi.Middleware;

internal sealed class ApiNoCacheMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.OnStarting(
                static state =>
                {
                    var httpContext = (HttpContext)state;
                    httpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
                    httpContext.Response.Headers[HeaderNames.Pragma] = "no-cache";
                    httpContext.Response.Headers[HeaderNames.Expires] = "0";
                    return Task.CompletedTask;
                },
                context);
        }

        return _next(context);
    }
}
