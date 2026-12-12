using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class RateLimitingExtensions
{
    public static RateLimiterSettings AddFileScanRateLimiting(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<RateLimiterSettings>()
            .BindConfiguration(RateLimiterSettings.SectionName)
            .Validate(
                IsValidRateLimiterSettings,
                "RateLimiter settings must have positive PermitLimit, WindowSeconds, and Scan.ConcurrencyLimit, and non-negative QueueLimit.")
            .ValidateOnStart();

        var settings = new RateLimiterSettings();
        builder.Configuration.GetSection(RateLimiterSettings.SectionName).Bind(settings);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = static (
                rejectedContext,
                _) => HandleRateLimitRejectedAsync(rejectedContext);

            options.AddPolicy(
                FileScanAuthConstants.ScanRateLimitPolicy,
                static httpContext => CreateScanPartitionLimiter(
                    httpContext,
                    httpContext.RequestServices.GetRequiredService<IOptions<RateLimiterSettings>>().Value));

            options.AddPolicy(
                FileScanAuthConstants.AdminRateLimitPolicy,
                static httpContext => CreateAdminPartitionLimiter(
                    httpContext,
                    httpContext.RequestServices.GetRequiredService<IOptions<RateLimiterSettings>>().Value));
        });

        return settings;
    }

    internal static bool IsValidRateLimiterSettings(RateLimiterSettings settings) =>
        settings.Scan.PermitLimit > 0
        && settings.Scan.WindowSeconds > 0
        && settings.Scan.ConcurrencyLimit > 0
        && settings.Scan.QueueLimit >= 0
        && settings.Admin.PermitLimit > 0
        && settings.Admin.WindowSeconds > 0
        && settings.Admin.QueueLimit >= 0;

    internal static string ResolvePartitionKey(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (httpContext.User.Identity?.IsAuthenticated == true)
        {
            var oid = httpContext.User.FindFirst("oid")?.Value;
            if (!string.IsNullOrWhiteSpace(oid))
            {
                return $"oid:{oid.Trim()}";
            }

            var appId = httpContext.User.FindFirst("azp")?.Value
                        ?? httpContext.User.FindFirst("appid")?.Value;
            if (!string.IsNullOrWhiteSpace(appId))
            {
                return $"app:{appId.Trim()}";
            }
        }

        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString();
        return !string.IsNullOrWhiteSpace(remoteIp)
            ? $"ip:{remoteIp}"
            : "ip:unknown";
    }

    internal static RateLimitPartition<string> CreateScanPartitionLimiter(
        HttpContext httpContext,
        RateLimiterSettings settings)
    {
        if (!settings.Enabled)
        {
            return RateLimitPartition.GetNoLimiter("disabled");
        }

        var partitionKey = ResolvePartitionKey(httpContext);
        var scanRule = settings.Scan;
        return RateLimitPartition.Get(
            $"scan:{partitionKey}",
            _ => new CompositeScanRateLimiter(scanRule));
    }

    internal static RateLimitPartition<string> CreateAdminPartitionLimiter(
        HttpContext httpContext,
        RateLimiterSettings settings)
    {
        if (!settings.Enabled)
        {
            return RateLimitPartition.GetNoLimiter("disabled");
        }

        var partitionKey = ResolvePartitionKey(httpContext);
        var adminRule = settings.Admin;
        return RateLimitPartition.GetFixedWindowLimiter(
            $"admin:{partitionKey}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = adminRule.PermitLimit,
                Window = TimeSpan.FromSeconds(adminRule.WindowSeconds),
                QueueLimit = adminRule.QueueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
    }

    private static async ValueTask HandleRateLimitRejectedAsync(OnRejectedContext context)
    {
        var httpContext = context.HttpContext;
        if (httpContext.Response.HasStarted)
        {
            return;
        }

        var retryAfterSeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 60;

        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.Headers[HeaderNames.RetryAfter] =
            retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

        var logger = httpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(RateLimitingExtensions));
        if (logger is not null)
        {
            WebApiLogMessages.LogRateLimitRejected(
                logger,
                LogEntrySanitizer.Sanitize(httpContext.GetEndpoint()?.DisplayName),
                LogEntrySanitizer.Sanitize(ResolvePartitionKey(httpContext)),
                LogEntrySanitizer.Sanitize(httpContext.Request.Path.Value));
        }

        var problemDetailsService = httpContext.RequestServices.GetService<IProblemDetailsService>();
        if (problemDetailsService is not null)
        {
            var written = await problemDetailsService.TryWriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = httpContext,
                        ProblemDetails = new ProblemDetails
                        {
                            Status = StatusCodes.Status429TooManyRequests,
                            Title = "Too many requests.",
                            Detail = "Rate limit exceeded. Retry after the interval specified in Retry-After.",
                        },
                    })
                .ConfigureAwait(false);
            if (written)
            {
                return;
            }
        }

        await TypedResults.Problem(
                detail: "Rate limit exceeded. Retry after the interval specified in Retry-After.",
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many requests.")
            .ExecuteAsync(httpContext)
            .ConfigureAwait(false);
    }

    internal sealed class CompositeScanRateLimiter(ScanRateLimitRule rule) : RateLimiter
    {
        private readonly FixedWindowRateLimiter _windowLimiter = new(
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = rule.PermitLimit,
                Window = TimeSpan.FromSeconds(rule.WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            });

        private readonly ConcurrencyLimiter _concurrencyLimiter = new(
            new ConcurrencyLimiterOptions
            {
                PermitLimit = rule.ConcurrencyLimit,
                QueueLimit = rule.QueueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });

        public override TimeSpan? IdleDuration => _windowLimiter.IdleDuration;

        public override RateLimiterStatistics? GetStatistics() => _windowLimiter.GetStatistics();

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification =
                "Returned RateLimitLease ownership transfers to caller; partial leases are disposed on failure.")]
        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
#pragma warning disable IDISP001
            var windowLease = _windowLimiter.AttemptAcquire(permitCount);
#pragma warning restore IDISP001
            if (!windowLease.IsAcquired)
            {
#pragma warning disable IDISP011
                return windowLease;
#pragma warning restore IDISP011
            }

#pragma warning disable IDISP001
            var concurrencyLease = _concurrencyLimiter.AttemptAcquire(permitCount);
#pragma warning restore IDISP001
            if (!concurrencyLease.IsAcquired)
            {
                windowLease.Dispose();
                return concurrencyLease;
            }

            return new CompositeLease(windowLease, concurrencyLease);
        }

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification =
                "Returned RateLimitLease ownership transfers to caller; partial leases are disposed on failure.")]
        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
            int permitCount,
            CancellationToken cancellationToken)
        {
#pragma warning disable IDISP001
            var windowLease = await _windowLimiter.AcquireAsync(permitCount, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
            if (!windowLease.IsAcquired)
            {
#pragma warning disable IDISP011
                return windowLease;
#pragma warning restore IDISP011
            }

            var transferred = false;
            try
            {
#pragma warning disable IDISP001
                var concurrencyLease = await _concurrencyLimiter
                    .AcquireAsync(permitCount, cancellationToken)
                    .ConfigureAwait(false);
#pragma warning restore IDISP001
                if (!concurrencyLease.IsAcquired)
                {
                    return concurrencyLease;
                }

                var composite = new CompositeLease(windowLease, concurrencyLease);
                transferred = true;
                return composite;
            }
            finally
            {
                if (!transferred)
                {
                    windowLease.Dispose();
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _concurrencyLimiter.Dispose();
                _windowLimiter.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override async ValueTask DisposeAsyncCore()
        {
            await _concurrencyLimiter.DisposeAsync().ConfigureAwait(false);
            await _windowLimiter.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsyncCore().ConfigureAwait(false);
        }

        private sealed class CompositeLease(
            RateLimitLease first,
            RateLimitLease second) : RateLimitLease
        {
            public override bool IsAcquired => first.IsAcquired && second.IsAcquired;

            public override IEnumerable<string> MetadataNames => first.MetadataNames;

            public override bool TryGetMetadata(
                string metadataName,
                out object? metadata) =>
                first.TryGetMetadata(metadataName, out metadata)
                || second.TryGetMetadata(metadataName, out metadata);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
#pragma warning disable IDISP007
                    second.Dispose();
                    first.Dispose();
#pragma warning restore IDISP007
                }

                base.Dispose(disposing);
            }
        }
    }
}
