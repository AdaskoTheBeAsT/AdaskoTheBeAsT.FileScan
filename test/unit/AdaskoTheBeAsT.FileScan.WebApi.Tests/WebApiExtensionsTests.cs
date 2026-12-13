using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.WebApi.Extensions;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.WebApi.Tests;

public sealed class WebApiExtensionsTests
{
    [Fact]
    public async Task AuthenticationExtensions_ValidatesBuildsIssuersAudiencesRolesAndTenantAsync()
    {
        // IsValidAzureAdSettings
        AuthenticationExtensions.IsValidAzureAdSettings(new AzureAdSettings()).Should().BeFalse();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                })
            .Should()
            .BeFalse();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                    ClientId = "c",
                    ClockSkew = TimeSpan.FromSeconds(-1),
                })
            .Should()
            .BeFalse();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                    ClientId = "c",
                    ClockSkew = TimeSpan.FromMinutes(11),
                })
            .Should()
            .BeFalse();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                    ClientId = "c",
                    Instance = "http://insecure.local",
                })
            .Should()
            .BeFalse();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                    ClientId = "c",
                    Instance = " ",
                })
            .Should()
            .BeTrue();
        AuthenticationExtensions.IsValidAzureAdSettings(
                new AzureAdSettings
                {
                    TenantId = "t",
                    ClientId = "c",
                    Instance = "https://login.microsoftonline.com/",
                })
            .Should()
            .BeTrue();

        // BuildValidIssuers and BuildValidAudiences
        var aad = new AzureAdSettings
        {
            Instance = "https://login.microsoftonline.com/",
            TenantId = "tenant-1",
            ClientId = "client-1",
            Audience = "https://api.example.com",
            AllowV1Tokens = true,
        };
        aad.ValidAudiences.Add("api://custom");
        aad.ValidAudiences.Add(" ");

        AuthenticationExtensions.BuildValidIssuers(aad)
            .Should()
            .BeEquivalentTo(
                "https://login.microsoftonline.com/tenant-1/v2.0",
                "https://sts.windows.net/tenant-1/");
        AuthenticationExtensions.BuildValidIssuers(
                new AzureAdSettings
                {
                    Instance = " ",
                    TenantId = "t2",
                })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("https://login.microsoftonline.com/t2/v2.0");

        AuthenticationExtensions.BuildValidAudiences(aad)
            .Should()
            .BeEquivalentTo("client-1", "api://client-1", "https://api.example.com", "api://custom");

        // HasAnyRoleOrScope
        var unauth = new ClaimsPrincipal(new ClaimsIdentity());
        AuthenticationExtensions.HasAnyRoleOrScope(unauth, ["FileScan.Scan"], ["FileScan.Scan"]).Should().BeFalse();

        var roleUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim("roles", "FileScan.Scan")], "Bearer"));
        AuthenticationExtensions.HasAnyRoleOrScope(roleUser, ["FileScan.Scan"], []).Should().BeTrue();
        AuthenticationExtensions.HasAnyRoleOrScope(roleUser, [], []).Should().BeFalse();

        var scopeUser = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim("http://schemas.microsoft.com/identity/claims/scope", "read FileScan.Admin")],
                "Bearer"));
        AuthenticationExtensions.HasAnyRoleOrScope(scopeUser, [], ["FileScan.Admin"]).Should().BeTrue();
        AuthenticationExtensions.HasAnyRoleOrScope(scopeUser, ["Other"], ["OtherScope"]).Should().BeFalse();

        // ValidateTenantAndAllowedClient
        var scheme = new AuthenticationScheme(
            JwtBearerDefaults.AuthenticationScheme,
            displayName: null,
            typeof(JwtBearerHandler));
        var jwtOpts = new JwtBearerOptions();
        await using var sp = new ServiceCollection().AddLogging().BuildServiceProvider();

        var ctxNoPrincipal = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = sp,
            },
            scheme,
            jwtOpts);
        AuthenticationExtensions.ValidateTenantAndAllowedClient(ctxNoPrincipal, aad);
        ctxNoPrincipal.Result.Should().NotBeNull();

        var wrongTenantCtx = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = sp,
            },
            scheme,
            jwtOpts)
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tid", "wrong")], "Bearer")),
        };
        AuthenticationExtensions.ValidateTenantAndAllowedClient(wrongTenantCtx, aad);
        wrongTenantCtx.Result.Should().NotBeNull();

        var okTenantNoAllowList = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = sp,
            },
            scheme,
            jwtOpts)
        {
            Principal = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [new Claim("http://schemas.microsoft.com/identity/claims/tenantid", "tenant-1")],
                    "Bearer")),
        };
        AuthenticationExtensions.ValidateTenantAndAllowedClient(okTenantNoAllowList, aad);
        okTenantNoAllowList.Result.Should().BeNull();

        aad.AllowedClientIds.Add("allowed-app");
        var blockedAppCtx = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = sp,
            },
            scheme,
            jwtOpts)
        {
            Principal = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("tid", "tenant-1"), new Claim("appid", "other-app")], "Bearer")),
        };
        AuthenticationExtensions.ValidateTenantAndAllowedClient(blockedAppCtx, aad);
        blockedAppCtx.Result.Should().NotBeNull();

        var allowedAppCtx = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = sp,
            },
            scheme,
            jwtOpts)
        {
            Principal = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("tid", "tenant-1"), new Claim("azp", "allowed-app")], "Bearer")),
        };
        AuthenticationExtensions.ValidateTenantAndAllowedClient(allowedAppCtx, aad);
        allowedAppCtx.Result.Should().BeNull();

        // AddFileScanAuthenticationAndAuthorization: disabled in Production throws
        var prodDisabled = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
            });
        prodDisabled.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:Enabled"] = "false",
            });
        Action prodAct = () => prodDisabled.AddFileScanAuthenticationAndAuthorization();
        prodAct.Should().Throw<InvalidOperationException>();

        // Disabled in Development registers allow-all policies
        var devDisabled = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
            });
        devDisabled.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:Enabled"] = "false",
            });
        devDisabled.AddFileScanAuthenticationAndAuthorization().Enabled.Should().BeFalse();

        // Enabled registers JWT bearer + post-configured TokenValidationParameters + OnTokenValidated + fail-closed policies
        var prodEnabled = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
            });
        prodEnabled.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:Enabled"] = "true",
                ["AzureAd:TenantId"] = "tenant-1",
                ["AzureAd:ClientId"] = "client-1",
                ["AzureAd:DisableInboundClaimsMapping"] = "false",
            });
        prodEnabled.AddFileScanAuthenticationAndAuthorization().Enabled.Should().BeTrue();
        await using var authSp = prodEnabled.Services.BuildServiceProvider();
        var configuredJwt = authSp.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        configuredJwt.TokenValidationParameters.ValidIssuers.Should()
            .Contain("https://login.microsoftonline.com/tenant-1/v2.0");
        configuredJwt.Events.OnTokenValidated.Should().NotBeNull();

        // Missing roles/scp fails inside Microsoft.Identity.Web existingOnTokenValidated -> early return branch
        var missingScopeCtx = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = authSp,
            },
            scheme,
            configuredJwt)
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tid", "tenant-1")], "Bearer")),
        };
        await configuredJwt.Events.OnTokenValidated(missingScopeCtx);
        missingScopeCtx.Result.Should().NotBeNull();

        // With valid role + tenant passes both existingOnTokenValidated and ValidateTenantAndAllowedClient
        var validatedCtx = new TokenValidatedContext(
            new DefaultHttpContext
            {
                RequestServices = authSp,
            },
            scheme,
            configuredJwt)
        {
            Principal = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("tid", "tenant-1"), new Claim("roles", "FileScan.Scan")], "Bearer")),
        };
        await configuredJwt.Events.OnTokenValidated(validatedCtx);
        validatedCtx.Result.Should().BeNull();

        var authzService = authSp.GetRequiredService<IAuthorizationPolicyProvider>();
        (await authzService.GetPolicyAsync(FileScanAuthConstants.ScanPolicy)).Should().NotBeNull();
        (await authzService.GetPolicyAsync(FileScanAuthConstants.AdminPolicy)).Should().NotBeNull();
    }

    [Fact]
    public void EngineAndGrpcExtensions_ValidateAndRegister()
    {
        // EngineHostingExtensions
        Action nullConfig = () => EngineHostingExtensions.ResolveEnabledEngines(null!);
        nullConfig.Should().Throw<ArgumentNullException>();
        Action nullEngineBuilder = () => ((WebApplicationBuilder)null!).AddConfiguredScanEngines();
        nullEngineBuilder.Should().Throw<ArgumentNullException>();

        var defaultEngines = EngineHostingExtensions.ResolveEnabledEngines(new ConfigurationBuilder().Build());
        defaultEngines.Should().Contain("yarax");

        var explicitConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanEngines:Enabled:0"] = "yarax-remote",
                    ["FileScanEngines:Enabled:1"] = " ",
                    ["FileScanEngines:Enabled:2"] = "clamav",
                })
            .Build();
        EngineHostingExtensions.ResolveEnabledEngines(explicitConfig)
            .Should()
            .BeEquivalentTo("yarax-remote", "clamav");

        var badEngineBuilder = WebApplication.CreateBuilder();
        badEngineBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["FileScanEngines:Enabled:0"] = "unknown",
            });
        Action noEngine = () => badEngineBuilder.AddConfiguredScanEngines();
        noEngine.Should().Throw<InvalidOperationException>();

        var multiBuilder = WebApplication.CreateBuilder();
        multiBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["FileScanEngines:Enabled:0"] = "yarax-remote",
                ["FileScanEngines:Enabled:1"] = "clamav",
                ["FileScan:Engines:YaraXRemote:Endpoint"] = "http://127.0.0.1:5001",
            });
        multiBuilder.AddConfiguredScanEngines().Should().HaveCount(2);
        multiBuilder.Services.Should().Contain(d => d.ServiceType == typeof(IScanEngine));

        // GrpcExtensions
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    HttpPort = 0,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    HttpPort = 70000,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    HttpPort = 8080,
                    Port = 8080,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    HttpPort = 8080,
                    Port = 0,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    MaxReceiveMessageSizeBytes = 0,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    MaxSendMessageSizeBytes = 0,
                })
            .Should()
            .BeFalse();
        GrpcExtensions.IsValidGrpcSettings(
                new GrpcSettings
                {
                    HttpPort = 8080,
                    Port = 8081,
                })
            .Should()
            .BeTrue();

        var invalidGrpcBuilder = WebApplication.CreateBuilder();
        invalidGrpcBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Grpc:HttpPort"] = "0",
            });
        Action invalidGrpc = () => invalidGrpcBuilder.AddFileScanGrpc();
        invalidGrpc.Should().Throw<InvalidOperationException>();

        var disabledGrpcBuilder = WebApplication.CreateBuilder();
        disabledGrpcBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Grpc:Enabled"] = "false",
            });
        disabledGrpcBuilder.AddFileScanGrpc().Enabled.Should().BeFalse();

        var enabledGrpcBuilder = WebApplication.CreateBuilder();
        enabledGrpcBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Grpc:Enabled"] = "true",
                ["Grpc:Port"] = "8081",
                ["Grpc:MaxReceiveMessageSizeBytes"] = "1048576",
            });
        enabledGrpcBuilder.AddFileScanGrpc().Enabled.Should().BeTrue();

        Action nullGrpcEndpoints = () => ((IEndpointRouteBuilder)null!).MapFileScanGrpcEndpoints();
        nullGrpcEndpoints.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task KestrelForwardedHeadersCorsOpenApiAndSecurityHeaders_CoverAllBranchesAsync()
    {
        // Kestrel limits
        KestrelAndHostingExtensions.IsValidKestrelLimits(new KestrelLimitsSettings()).Should().BeTrue();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    KeepAliveTimeoutSeconds = 0,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    RequestHeadersTimeoutSeconds = 0,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    MaxConcurrentConnections = 0,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    MaxConcurrentUpgradedConnections = -1,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    DefaultMaxRequestBodySize = 512,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    MaxRequestHeadersTotalSize = 512,
                })
            .Should()
            .BeFalse();
        KestrelAndHostingExtensions.IsValidKestrelLimits(
                new KestrelLimitsSettings
                {
                    MaxRequestHeaderCount = 5,
                })
            .Should()
            .BeFalse();

        // CORS validation
        KestrelAndHostingExtensions.IsValidCorsSettings(
                new CorsSettings
                {
                    Enabled = false,
                })
            .Should()
            .BeTrue();
        KestrelAndHostingExtensions.IsValidCorsSettings(
                new CorsSettings
                {
                    Enabled = true,
                })
            .Should()
            .BeFalse();
        var wildcardCors = new CorsSettings
        {
            Enabled = true,
        };
        wildcardCors.AllowedOrigins.Add("*");
        KestrelAndHostingExtensions.IsValidCorsSettings(wildcardCors).Should().BeFalse();
        var validCors = new CorsSettings
        {
            Enabled = true,
        };
        validCors.AllowedOrigins.Add("https://app.example.com");
        KestrelAndHostingExtensions.IsValidCorsSettings(validCors).Should().BeTrue();

        // ForwardedHeaders validation & CIDR parsing
        KestrelAndHostingExtensions.TryParseIpNetwork(cidr: null, out _).Should().BeFalse();
        KestrelAndHostingExtensions.TryParseIpNetwork("not-a-cidr", out _).Should().BeFalse();
        KestrelAndHostingExtensions.TryParseIpNetwork("10.0.0.0/8", out _).Should().BeTrue();

        KestrelAndHostingExtensions.IsValidForwardedHeadersSettings(
                new ForwardedHeadersSettings
                {
                    Enabled = false,
                })
            .Should()
            .BeTrue();
        KestrelAndHostingExtensions.IsValidForwardedHeadersSettings(
                new ForwardedHeadersSettings
                {
                    Enabled = true,
                    ForwardLimit = 0,
                })
            .Should()
            .BeFalse();
        var badProxy = new ForwardedHeadersSettings
        {
            Enabled = true,
        };
        badProxy.KnownProxies.Add("bad-ip");
        KestrelAndHostingExtensions.IsValidForwardedHeadersSettings(badProxy).Should().BeFalse();
        var badNet = new ForwardedHeadersSettings
        {
            Enabled = true,
        };
        badNet.KnownNetworks.Add("bad-net");
        KestrelAndHostingExtensions.IsValidForwardedHeadersSettings(badNet).Should().BeFalse();

        // Builder registrations
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ForwardedHeaders:Enabled"] = "true",
                ["ForwardedHeaders:ForwardLimit"] = "2",
                ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
                ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/8",
                ["Cors:Enabled"] = "true",
                ["Cors:AllowCredentials"] = "true",
                ["Cors:AllowedOrigins:0"] = "https://portal.example.com",
                ["Cors:AllowedMethods:0"] = " ",
                ["Cors:AllowedHeaders:0"] = " ",
                ["OpenApi:Enabled"] = "true",
                ["OpenApi:RequireAuthorization"] = "true",
            });
        builder.ConfigureFileScanKestrel();
        builder.AddFileScanForwardedHeaders().Enabled.Should().BeTrue();
        builder.AddFileScanCors().Enabled.Should().BeTrue();
        builder.AddFileScanOpenApi().Enabled.Should().BeTrue();

        await using var sp = builder.Services.BuildServiceProvider();
        var fwdOpts = sp.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        fwdOpts.ForwardLimit.Should().Be(2);
        fwdOpts.KnownProxies.Should().Contain(IPAddress.Loopback);
        fwdOpts.KnownIPNetworks.Should().HaveCount(2); // default loopback + 10.0.0.0/8

        var corsOpts = sp.GetRequiredService<IOptions<CorsOptions>>().Value;
        var corsPolicy = corsOpts.GetPolicy(FileScanAuthConstants.CorsPolicyName);
        corsPolicy.Should().NotBeNull();
        corsPolicy.SupportsCredentials.Should().BeTrue();

        // Invalid CORS throws on AddFileScanCors
        var badCorsBuilder = WebApplication.CreateBuilder();
        badCorsBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Cors:Enabled"] = "true",
                ["Cors:AllowedOrigins:0"] = "*",
            });
        Action badCors = () => badCorsBuilder.AddFileScanCors();
        badCors.Should().Throw<InvalidOperationException>();

        // SecurityHeadersExtensions
        Action nullHttps = () => SecurityHeadersExtensions.BuildApiSecurityHeaderPolicy(null!);
        nullHttps.Should().Throw<ArgumentNullException>();
        SecurityHeadersExtensions.BuildApiSecurityHeaderPolicy(
                new HttpsSettings
                {
                    EnableHsts = true,
                })
            .Should()
            .NotBeNull();
        SecurityHeadersExtensions.BuildApiSecurityHeaderPolicy(
                new HttpsSettings
                {
                    EnableHsts = false,
                })
            .Should()
            .NotBeNull();
    }

    [Fact]
    public async Task RateLimitingExtensions_CoversPartitioningCompositeLimiterAndValidationAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        RateLimitingExtensions.IsValidRateLimiterSettings(new RateLimiterSettings()).Should().BeTrue();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Scan = new ScanRateLimitRule
                    {
                        PermitLimit = 0,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Scan = new ScanRateLimitRule
                    {
                        WindowSeconds = 0,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Scan = new ScanRateLimitRule
                    {
                        ConcurrencyLimit = 0,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Scan = new ScanRateLimitRule
                    {
                        QueueLimit = -1,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Admin = new AdminRateLimitRule
                    {
                        PermitLimit = 0,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Admin = new AdminRateLimitRule
                    {
                        WindowSeconds = 0,
                    },
                })
            .Should()
            .BeFalse();
        RateLimitingExtensions.IsValidRateLimiterSettings(
                new RateLimiterSettings
                {
                    Admin = new AdminRateLimitRule
                    {
                        QueueLimit = -1,
                    },
                })
            .Should()
            .BeFalse();

        // ResolvePartitionKey
        var oidCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "u-1")], "Bearer")),
        };
        RateLimitingExtensions.ResolvePartitionKey(oidCtx).Should().Be("oid:u-1");

        var appCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("appid", "a-1")], "Bearer")),
        };
        RateLimitingExtensions.ResolvePartitionKey(appCtx).Should().Be("app:a-1");

        var ipCtx = new DefaultHttpContext();
        ipCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        RateLimitingExtensions.ResolvePartitionKey(ipCtx).Should().Be("ip:127.0.0.1");

        RateLimitingExtensions.ResolvePartitionKey(new DefaultHttpContext()).Should().Be("ip:unknown");

        // Disabled vs enabled partitions
        var disabledRateSettings = new RateLimiterSettings
        {
            Enabled = false,
        };
        RateLimitingExtensions.CreateScanPartitionLimiter(oidCtx, disabledRateSettings)
            .PartitionKey.Should()
            .Be("disabled");
        RateLimitingExtensions.CreateAdminPartitionLimiter(oidCtx, disabledRateSettings)
            .PartitionKey.Should()
            .Be("disabled");

        var enabledRateSettings = new RateLimiterSettings
        {
            Enabled = true,
        };
        RateLimitingExtensions.CreateScanPartitionLimiter(oidCtx, enabledRateSettings)
            .PartitionKey.Should()
            .Be("scan:oid:u-1");
        RateLimitingExtensions.CreateAdminPartitionLimiter(oidCtx, enabledRateSettings)
            .PartitionKey.Should()
            .Be("admin:oid:u-1");

        // CompositeScanRateLimiter: sync AttemptAcquire + async AcquireAsync + concurrency + window exhaustion + metadata + Dispose/DisposeAsync
        await using (var syncLimiter = new RateLimitingExtensions.CompositeScanRateLimiter(
                         new ScanRateLimitRule
                         {
                             PermitLimit = 2,
                             WindowSeconds = 60,
                             ConcurrencyLimit = 1,
                             QueueLimit = 0,
                         }))
        {
            syncLimiter.GetStatistics().Should().NotBeNull();
            _ = syncLimiter.IdleDuration;

            using var lease1 = syncLimiter.AttemptAcquire(1);
            lease1.IsAcquired.Should().BeTrue();
            lease1.MetadataNames.Should().NotBeNull();
            lease1.TryGetMetadata("MISSING", out _).Should().BeFalse();

            // Concurrency limit (1) reached while lease1 is held
            using var concurrencyDenied = syncLimiter.AttemptAcquire(1);
            concurrencyDenied.IsAcquired.Should().BeFalse();
        }

        ExerciseSyncCompositeRateLimiterDispose();

        await using var asyncLimiter = new RateLimitingExtensions.CompositeScanRateLimiter(
            new ScanRateLimitRule
            {
                PermitLimit = 2,
                WindowSeconds = 60,
                ConcurrencyLimit = 1,
                QueueLimit = 0,
            });

        using (var firstAsync = await asyncLimiter.AcquireAsync(1, ct))
        {
            firstAsync.IsAcquired.Should().BeTrue();
            using var secondConcurrencyDenied = await asyncLimiter.AcquireAsync(1, ct);
            secondConcurrencyDenied.IsAcquired.Should().BeFalse();
        }

        using var third = await asyncLimiter.AcquireAsync(1, ct);
        using var fourth = await asyncLimiter.AcquireAsync(1, ct);
        using var windowDenied = asyncLimiter.AttemptAcquire(1);
        windowDenied.IsAcquired.Should().BeFalse();
    }

    [Fact]
    public async Task OpenTelemetryExtensions_CoversDisabledValidAndInvalidConfigurationsAsync()
    {
        var logger = NullLogger.Instance;

        // 1. Disabled by default when OpenTelemetry is not enabled
        var disabledBuilder = WebApplication.CreateBuilder();
        var disabled = disabledBuilder.AddOptionalFileScanOpenTelemetry();
        disabled.Enabled.Should().BeFalse();
        disabled.LogIfEnabled(logger);

        // 2. Enabled=true but no exporters configured -> disabled
        var noExporterBuilder = WebApplication.CreateBuilder();
        noExporterBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:ServiceName"] = " ",
            });
        var noExporter = noExporterBuilder.AddOptionalFileScanOpenTelemetry();
        noExporter.Enabled.Should().BeFalse();
        noExporter.ServiceName.Should().Be("AdaskoTheBeAsT.FileScan.WebApi");

        // 3. Enabled with OTLP grpc + Azure Monitor + all instrumentations (build app to execute ConfigureResource & exporters)
        var fullBuilder = WebApplication.CreateBuilder();
        fullBuilder.Configuration.Sources.Clear();
        fullBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:ServiceName"] = "filescan-api",
                ["OpenTelemetry:ServiceNamespace"] = "sec",
                ["OpenTelemetry:OtlpEndpoint"] = "https://otel.example.com:4317",
                ["OpenTelemetry:OtlpProtocol"] = "grpc",
                ["OpenTelemetry:AzureMonitorConnectionString"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://westus2-0.in.applicationinsights.azure.com/",
                ["OpenTelemetry:EnableTracing"] = "true",
                ["OpenTelemetry:EnableMetrics"] = "true",
                ["OpenTelemetry:EnableLogging"] = "true",
                ["OpenTelemetry:EnableLiveMetrics"] = "false",
                ["OpenTelemetry:EnableHttpClientInstrumentation"] = "true",
                ["OpenTelemetry:EnableRuntimeInstrumentation"] = "true",
                ["OpenTelemetry:EnableProcessInstrumentation"] = "true",
            });
        var full = fullBuilder.AddOptionalFileScanOpenTelemetry();
        full.Enabled.Should().BeTrue();
        full.OtlpEnabled.Should().BeTrue();
        full.AzureMonitorEnabled.Should().BeTrue();
        full.LogIfEnabled(logger);
        await using (var fullApp = fullBuilder.Build())
        {
            fullApp.Services.GetService<TracerProvider>().Should().NotBeNull();
            fullApp.Services.GetService<MeterProvider>().Should().NotBeNull();
        }

        // 4. Env fallback + blank OtlpProtocol + blank ServiceNamespace + disabled tracing/metrics/logging
        var envBuilder = WebApplication.CreateBuilder();
        envBuilder.Configuration.Sources.Clear();
        envBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:ServiceNamespace"] = " ",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4318",
                ["OpenTelemetry:EnableTracing"] = "true",
                ["OpenTelemetry:EnableMetrics"] = "false",
                ["OpenTelemetry:EnableLogging"] = "false",
            });
        var envInfo = envBuilder.AddOptionalFileScanOpenTelemetry();
        envInfo.Enabled.Should().BeTrue();
        envInfo.OtlpEnabled.Should().BeTrue();
        await using (var envApp = envBuilder.Build())
        {
            envApp.Services.GetService<TracerProvider>().Should().NotBeNull();
        }

        // 4b. http/protobuf protocol + disabled tracing/metrics/logging
        var httpProtoBuilder = WebApplication.CreateBuilder();
        httpProtoBuilder.Configuration.Sources.Clear();
        httpProtoBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4318",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["OpenTelemetry:EnableTracing"] = "false",
                ["OpenTelemetry:EnableMetrics"] = "false",
                ["OpenTelemetry:EnableLogging"] = "false",
            });
        httpProtoBuilder.AddOptionalFileScanOpenTelemetry().OtlpEnabled.Should().BeTrue();

        // 5. Invalid OTLP endpoint throws
        var badUriBuilder = WebApplication.CreateBuilder();
        badUriBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:OtlpEndpoint"] = "ftp://invalid.local",
            });
        Action badUri = () => badUriBuilder.AddOptionalFileScanOpenTelemetry();
        badUri.Should().Throw<InvalidOperationException>();

        // 6. Invalid OTLP protocol throws
        var badProtoBuilder = WebApplication.CreateBuilder();
        badProtoBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:OtlpEndpoint"] = "http://localhost:4317",
                ["OpenTelemetry:OtlpProtocol"] = "udp",
            });
        Action badProto = () => badProtoBuilder.AddOptionalFileScanOpenTelemetry();
        badProto.Should().Throw<InvalidOperationException>();
    }

    private static void ExerciseSyncCompositeRateLimiterDispose()
    {
        using var syncDisposed = new RateLimitingExtensions.CompositeScanRateLimiter(
            new ScanRateLimitRule
            {
                PermitLimit = 1,
                WindowSeconds = 60,
                ConcurrencyLimit = 1,
                QueueLimit = 0,
            });
        using var l1 = syncDisposed.AttemptAcquire(1);
        l1.IsAcquired.Should().BeTrue();
        using var l2 = syncDisposed.AttemptAcquire(1);
        l2.IsAcquired.Should().BeFalse();
    }
}
