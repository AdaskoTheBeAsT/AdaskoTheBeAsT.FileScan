using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.WebApi.Middleware;

internal sealed class CallerIdentityMiddleware(
    RequestDelegate next,
    ILogger<CallerIdentityMiddleware> logger)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    private readonly ILogger<CallerIdentityMiddleware> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var principal = context.User;
        var isAuthenticated = principal.Identity?.IsAuthenticated == true;

        var oid = isAuthenticated
            ? LogEntrySanitizer.Sanitize(GetFirstClaimValue(principal, "oid", ClaimTypes.NameIdentifier, "sub"), 128)
            : "anonymous";
        var appId = isAuthenticated
            ? LogEntrySanitizer.Sanitize(GetFirstClaimValue(principal, "azp", "appid"), 128)
            : string.Empty;
        var tenantId = isAuthenticated
            ? LogEntrySanitizer.Sanitize(
                GetFirstClaimValue(principal, "tid", "http://schemas.microsoft.com/identity/claims/tenantid"),
                128)
            : string.Empty;
        var idType = ResolveIdentityType(principal, isAuthenticated);

        context.Items[FileScanAuthConstants.CallerOidItemKey] = oid;
        context.Items[FileScanAuthConstants.CallerAppIdItemKey] = appId;
        context.Items[FileScanAuthConstants.CallerTenantIdItemKey] = tenantId;
        context.Items[FileScanAuthConstants.CallerIdTypeItemKey] = idType;

        EnrichActivity(oid, appId, tenantId, idType);

        var scopeValues = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["CallerOid"] = oid,
            ["CallerIdType"] = idType,
        };
        if (!string.IsNullOrEmpty(appId))
        {
            scopeValues["CallerAppId"] = appId;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            scopeValues["CallerTenantId"] = tenantId;
        }

        using var scope = _logger.BeginScope(scopeValues);
        await _next(context).ConfigureAwait(false);
    }

    private static void EnrichActivity(
        string oid,
        string appId,
        string tenantId,
        string idType)
    {
        var activity = Activity.Current;
        if (activity is null)
        {
            return;
        }

        activity.SetTag("enduser.id", oid);
        activity.SetTag("auth.identity_type", idType);
        if (!string.IsNullOrEmpty(appId))
        {
            activity.SetTag("client.app_id", appId);
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            activity.SetTag("azure.tenant.id", tenantId);
        }
    }

    private static string ResolveIdentityType(
        ClaimsPrincipal principal,
        bool isAuthenticated)
    {
        if (!isAuthenticated)
        {
            return "anonymous";
        }

        var idtyp = GetFirstClaimValue(principal, "idtyp");
        if (!string.IsNullOrWhiteSpace(idtyp))
        {
            return LogEntrySanitizer.Sanitize(idtyp, 32);
        }

        var hasScope = !string.IsNullOrWhiteSpace(GetFirstClaimValue(principal, "scp"));
        return hasScope ? "user" : "app";
    }

    private static string? GetFirstClaimValue(
        ClaimsPrincipal principal,
        params string[] claimTypes)
    {
        foreach (var claimType in claimTypes)
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
