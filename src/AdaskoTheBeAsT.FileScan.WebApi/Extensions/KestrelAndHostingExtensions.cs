using System;
using System.Linq;
using System.Net;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class KestrelAndHostingExtensions
{
    public static void ConfigureFileScanKestrel(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<KestrelLimitsSettings>()
            .BindConfiguration(KestrelLimitsSettings.SectionName)
            .Validate(
                IsValidKestrelLimits,
                "KestrelLimits timeouts, header limits, connection limits, and DefaultMaxRequestBodySize must be valid positive values.")
            .ValidateOnStart();

        builder.WebHost.ConfigureKestrel(options =>
        {
            var configuration = options.ApplicationServices.GetRequiredService<IConfiguration>();
            var limits = new KestrelLimitsSettings();
            configuration.GetSection(KestrelLimitsSettings.SectionName).Bind(limits);

            var grpcSettings = new GrpcSettings();
            configuration.GetSection(GrpcSettings.SectionName).Bind(grpcSettings);

            options.AddServerHeader = limits.AddServerHeader;
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(Math.Max(1, limits.KeepAliveTimeoutSeconds));
            options.Limits.RequestHeadersTimeout =
                TimeSpan.FromSeconds(Math.Max(1, limits.RequestHeadersTimeoutSeconds));
            options.Limits.MaxConcurrentConnections = Math.Max(1, limits.MaxConcurrentConnections);
            options.Limits.MaxConcurrentUpgradedConnections = Math.Max(0, limits.MaxConcurrentUpgradedConnections);
            options.Limits.MaxRequestBodySize = Math.Max(1024, limits.DefaultMaxRequestBodySize);
            options.Limits.MaxRequestHeadersTotalSize = Math.Max(1024, limits.MaxRequestHeadersTotalSize);
            options.Limits.MaxRequestHeaderCount = Math.Max(10, limits.MaxRequestHeaderCount);

            if (grpcSettings.Enabled
                && grpcSettings.Port.HasValue
                && GrpcExtensions.IsValidGrpcSettings(grpcSettings))
            {
                options.ListenAnyIP(
                    grpcSettings.HttpPort,
                    static listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
                options.ListenAnyIP(
                    grpcSettings.Port.Value,
                    static listenOptions => listenOptions.Protocols = HttpProtocols.Http2);
            }
        });
    }

    public static ForwardedHeadersSettings AddFileScanForwardedHeaders(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<ForwardedHeadersSettings>()
            .BindConfiguration(ForwardedHeadersSettings.SectionName)
            .Validate(
                IsValidForwardedHeadersSettings,
                "ForwardedHeaders settings must have positive ForwardLimit and valid IP/CIDR entries when enabled.")
            .ValidateOnStart();

        var settings = new ForwardedHeadersSettings();
        builder.Configuration.GetSection(ForwardedHeadersSettings.SectionName).Bind(settings);
        if (!settings.Enabled)
        {
            return settings;
        }

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = Math.Max(1, settings.ForwardLimit);
            options.RequireHeaderSymmetry = false;

            foreach (var proxy in settings.KnownProxies)
            {
                if (!string.IsNullOrWhiteSpace(proxy)
                    && IPAddress.TryParse(proxy.Trim(), out var ip))
                {
                    options.KnownProxies.Add(ip);
                }
            }

            foreach (var network in settings.KnownNetworks)
            {
                if (TryParseIpNetwork(network, out var parsedNetwork))
                {
                    options.KnownIPNetworks.Add(parsedNetwork);
                }
            }
        });

        return settings;
    }

    public static CorsSettings AddFileScanCors(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<CorsSettings>()
            .BindConfiguration(CorsSettings.SectionName)
            .Validate(
                IsValidCorsSettings,
                "When Cors:Enabled is true, explicit AllowedOrigins must be configured without wildcard '*'.")
            .ValidateOnStart();

        var settings = new CorsSettings();
        builder.Configuration.GetSection(CorsSettings.SectionName).Bind(settings);
        if (!settings.Enabled)
        {
            return settings;
        }

        if (!IsValidCorsSettings(settings))
        {
            throw new InvalidOperationException(
                "Invalid CORS configuration: explicit AllowedOrigins must be configured without wildcard '*'.");
        }

        RegisterCorsPolicy(builder.Services, settings);
        return settings;
    }

    internal static bool IsValidKestrelLimits(KestrelLimitsSettings limits) =>
        limits.KeepAliveTimeoutSeconds > 0
        && limits.RequestHeadersTimeoutSeconds > 0
        && limits.MaxConcurrentConnections > 0
        && limits.MaxConcurrentUpgradedConnections >= 0
        && limits.DefaultMaxRequestBodySize >= 1024
        && limits.MaxRequestHeadersTotalSize >= 1024
        && limits.MaxRequestHeaderCount >= 10;

    internal static bool IsValidCorsSettings(CorsSettings settings)
    {
        if (!settings.Enabled)
        {
            return true;
        }

        var origins = settings.AllowedOrigins
            .Where(static o => !string.IsNullOrWhiteSpace(o))
            .Select(static o => o.Trim())
            .ToArray();
        if (origins.Length == 0)
        {
            return false;
        }

        return !origins.Any(static o => string.Equals(o, "*", StringComparison.Ordinal));
    }

    internal static bool IsValidForwardedHeadersSettings(ForwardedHeadersSettings settings)
    {
        if (!settings.Enabled)
        {
            return true;
        }

        if (settings.ForwardLimit <= 0)
        {
            return false;
        }

        if (settings.KnownProxies.Any(static p =>
                !string.IsNullOrWhiteSpace(p) && !IPAddress.TryParse(p.Trim(), out _)))
        {
            return false;
        }

        return settings.KnownNetworks.All(static n =>
            string.IsNullOrWhiteSpace(n) || TryParseIpNetwork(n, out _));
    }

    internal static bool TryParseIpNetwork(
        string? cidr,
        out System.Net.IPNetwork network)
    {
        if (string.IsNullOrWhiteSpace(cidr))
        {
            network = default;
            return false;
        }

        return System.Net.IPNetwork.TryParse(cidr.Trim(), out network);
    }

    private static void RegisterCorsPolicy(
        IServiceCollection services,
        CorsSettings settings)
    {
        var origins = settings.AllowedOrigins
            .Where(static o => !string.IsNullOrWhiteSpace(o))
            .Select(static o => o.Trim())
            .ToArray();
        var methods = settings.AllowedMethods
            .Where(static m => !string.IsNullOrWhiteSpace(m))
            .Select(static m => m.Trim())
            .ToArray();
        var headers = settings.AllowedHeaders
            .Where(static h => !string.IsNullOrWhiteSpace(h))
            .Select(static h => h.Trim())
            .ToArray();

        services.AddCors(options =>
        {
            options.AddPolicy(
                FileScanAuthConstants.CorsPolicyName,
                policy =>
                {
                    policy.WithOrigins(origins);
                    if (settings.AllowCredentials)
                    {
                        policy.AllowCredentials();
                    }

                    policy.WithMethods(methods.Length > 0 ? methods : ["GET", "POST"]);
                    policy.WithHeaders(
                        headers.Length > 0 ? headers : ["Authorization", "Content-Type", "X-Correlation-ID"]);
                });
        });
    }
}
