using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class AuthenticationExtensions
{
    private static readonly char[] ScopeSeparators = [' '];

    public static AuthenticationSettings AddFileScanAuthenticationAndAuthorization(
        this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<AuthenticationSettings>()
            .BindConfiguration(AuthenticationSettings.SectionName)
            .Validate(
                settings => settings.Enabled || builder.Environment.IsDevelopment(),
                "Authentication:Enabled=false is strictly forbidden outside the Development environment.")
            .ValidateOnStart();

        builder.Services
            .AddOptions<HttpsSettings>()
            .BindConfiguration(HttpsSettings.SectionName)
            .ValidateOnStart();

        var authSettings = new AuthenticationSettings();
        builder.Configuration.GetSection(AuthenticationSettings.SectionName).Bind(authSettings);

        if (!authSettings.Enabled
            && !builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Authentication:Enabled=false is strictly forbidden outside the Development environment.");
        }

        if (!authSettings.Enabled)
        {
            RegisterDevelopmentNoAuthAuthorization(builder.Services);
            return authSettings;
        }

        var azureAdSettings = new AzureAdSettings();
        builder.Configuration.GetSection(AzureAdSettings.SectionName).Bind(azureAdSettings);

        builder.Services
            .AddOptions<AzureAdSettings>()
            .BindConfiguration(AzureAdSettings.SectionName)
            .Validate(
                IsValidAzureAdSettings,
                "AzureAd:TenantId and AzureAd:ClientId must be configured with a valid HTTPS Instance and ClockSkew between 0 and 10 minutes when Authentication:Enabled is true.")
            .ValidateOnStart();

        RegisterMicrosoftIdentityWebApi(builder);
        RegisterFailClosedAuthorization(builder.Services, azureAdSettings);
        return authSettings;
    }

    internal static bool IsValidAzureAdSettings(AzureAdSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.TenantId)
            || string.IsNullOrWhiteSpace(settings.ClientId))
        {
            return false;
        }

        if (settings.ClockSkew < TimeSpan.Zero
            || settings.ClockSkew > TimeSpan.FromMinutes(10))
        {
            return false;
        }

        var instance = string.IsNullOrWhiteSpace(settings.Instance)
            ? AzureAdSettings.DefaultInstance
            : settings.Instance.Trim();
        return Uri.TryCreate(instance, UriKind.Absolute, out var uri)
               && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<string> BuildValidIssuers(AzureAdSettings settings)
    {
        var instance = (string.IsNullOrWhiteSpace(settings.Instance)
                ? AzureAdSettings.DefaultInstance
                : settings.Instance.Trim())
            .TrimEnd('/');
        var tenantId = settings.TenantId.Trim();

        var issuers = new List<string>(2)
        {
            $"{instance}/{tenantId}/v2.0",
        };
        if (settings.AllowV1Tokens)
        {
            issuers.Add($"https://sts.windows.net/{tenantId}/");
        }

        return issuers;
    }

    internal static IReadOnlyList<string> BuildValidAudiences(AzureAdSettings settings)
    {
        var audiences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.ClientId))
        {
            var clientId = settings.ClientId.Trim();
            audiences.Add(clientId);
            audiences.Add($"api://{clientId}");
        }

        if (!string.IsNullOrWhiteSpace(settings.Audience))
        {
            audiences.Add(settings.Audience.Trim());
        }

        foreach (var audience in settings.ValidAudiences.Where(static a => !string.IsNullOrWhiteSpace(a)))
        {
            audiences.Add(audience.Trim());
        }

        return [.. audiences];
    }

    internal static bool HasAnyRoleOrScope(
        ClaimsPrincipal user,
        IList<string> allowedRoles,
        IList<string> allowedScopes)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (HasAnyClaimMatch(user, allowedRoles, "roles", ClaimTypes.Role))
        {
            return true;
        }

        return HasAnyScopeMatch(user, allowedScopes);
    }

    internal static void ValidateTenantAndAllowedClient(
        TokenValidatedContext context,
        AzureAdSettings azureAd)
    {
        var principal = context.Principal;
        if (principal is null)
        {
            context.Fail("Missing token principal.");
            return;
        }

        var logger = context.HttpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(AuthenticationExtensions));

        var tokenTenantId = principal.FindFirst("tid")?.Value
                            ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value;
        if (string.IsNullOrWhiteSpace(tokenTenantId)
            || !string.Equals(tokenTenantId.Trim(), azureAd.TenantId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            if (logger is not null)
            {
                WebApiLogMessages.LogJwtTokenRejected(logger, "Tenant claim mismatch.");
            }

            context.Fail("Token tenant does not match the configured Entra ID tenant.");
            return;
        }

        if (azureAd.AllowedClientIds.Count == 0)
        {
            return;
        }

        var callerClientId = principal.FindFirst("azp")?.Value
                             ?? principal.FindFirst("appid")?.Value;
        var isAllowed = !string.IsNullOrWhiteSpace(callerClientId)
                        && azureAd.AllowedClientIds.Any(id =>
                            !string.IsNullOrWhiteSpace(id)
                            && string.Equals(id.Trim(), callerClientId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!isAllowed)
        {
            if (logger is not null)
            {
                WebApiLogMessages.LogJwtTokenRejected(logger, "Caller application is not in AllowedClientIds.");
            }

            context.Fail("Caller application is not authorized to access this API.");
        }
    }

    private static void RegisterMicrosoftIdentityWebApi(WebApplicationBuilder builder)
    {
        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApi(
                static _ =>
                {
                },
                identityOptions =>
                {
                    builder.Configuration.GetSection(AzureAdSettings.SectionName).Bind(identityOptions);
                    if (string.IsNullOrWhiteSpace(identityOptions.Instance))
                    {
                        identityOptions.Instance = AzureAdSettings.DefaultInstance;
                    }
                });

        builder.Services
            .AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .PostConfigure<IOptions<AzureAdSettings>>(static (
                jwtOptions,
                azureAdOptions) => ConfigureJwtBearerOptions(jwtOptions, azureAdOptions.Value));
    }

    private static void ConfigureJwtBearerOptions(
        JwtBearerOptions jwtOptions,
        AzureAdSettings azureAd)
    {
        jwtOptions.MapInboundClaims = !azureAd.DisableInboundClaimsMapping;
        jwtOptions.RequireHttpsMetadata = azureAd.RequireHttpsMetadata;
        jwtOptions.SaveToken = false;

        var tvp = jwtOptions.TokenValidationParameters;
        tvp.ValidateIssuer = azureAd.ValidateIssuer;
        tvp.ValidateAudience = azureAd.ValidateAudience;
        tvp.ValidateLifetime = azureAd.ValidateLifetime;
        tvp.ValidateIssuerSigningKey = true;
        tvp.ClockSkew = azureAd.ClockSkew;
        tvp.RoleClaimType = azureAd.DisableInboundClaimsMapping ? "roles" : ClaimTypes.Role;
        tvp.NameClaimType = "oid";
        tvp.IssuerValidator = null;
        tvp.ValidIssuers = BuildValidIssuers(azureAd);
        tvp.ValidAudiences = BuildValidAudiences(azureAd);

        var existingOnTokenValidated = jwtOptions.Events?.OnTokenValidated;
        jwtOptions.Events ??= new JwtBearerEvents();
        jwtOptions.Events.OnTokenValidated = async context =>
        {
            if (existingOnTokenValidated is not null)
            {
                await existingOnTokenValidated(context).ConfigureAwait(false);
                if (context.Result is not null)
                {
                    return;
                }
            }

            ValidateTenantAndAllowedClient(context, azureAd);
        };
    }

    private static void RegisterFailClosedAuthorization(
        IServiceCollection services,
        AzureAdSettings azureAd)
    {
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(
                new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build())
            .AddPolicy(
                FileScanAuthConstants.ScanPolicy,
                policy => policy
                    .RequireAuthenticatedUser()
                    .RequireAssertion(ctx => HasAnyRoleOrScope(ctx.User, azureAd.ScanRoles, azureAd.ScanScopes)))
            .AddPolicy(
                FileScanAuthConstants.AdminPolicy,
                policy => policy
                    .RequireAuthenticatedUser()
                    .RequireAssertion(ctx => HasAnyRoleOrScope(ctx.User, azureAd.AdminRoles, azureAd.AdminScopes)));
    }

    private static void RegisterDevelopmentNoAuthAuthorization(IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(
                FileScanAuthConstants.ScanPolicy,
                policy => policy.RequireAssertion(static _ => true))
            .AddPolicy(
                FileScanAuthConstants.AdminPolicy,
                policy => policy.RequireAssertion(static _ => true));
    }

    private static bool HasAnyClaimMatch(
        ClaimsPrincipal user,
        IList<string> expectedValues,
        params string[] claimTypes)
    {
        if (expectedValues.Count == 0)
        {
            return false;
        }

        return claimTypes
            .SelectMany(user.FindAll)
            .Any(claim => expectedValues.Any(expected =>
                !string.IsNullOrWhiteSpace(expected)
                && string.Equals(claim.Value.Trim(), expected.Trim(), StringComparison.Ordinal)));
    }

    private static bool HasAnyScopeMatch(
        ClaimsPrincipal user,
        IList<string> allowedScopes)
    {
        if (allowedScopes.Count == 0)
        {
            return false;
        }

        return user.FindAll("scp")
            .Concat(user.FindAll("http://schemas.microsoft.com/identity/claims/scope"))
            .SelectMany(static claim => claim.Value.Split(ScopeSeparators, StringSplitOptions.RemoveEmptyEntries))
            .Any(tokenScope => allowedScopes.Any(expected =>
                !string.IsNullOrWhiteSpace(expected)
                && string.Equals(tokenScope, expected.Trim(), StringComparison.Ordinal)));
    }
}
