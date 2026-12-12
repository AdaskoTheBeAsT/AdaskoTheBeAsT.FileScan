using System;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using Microsoft.AspNetCore.Builder;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class SecurityHeadersExtensions
{
    public static HeaderPolicyCollection BuildApiSecurityHeaderPolicy(HttpsSettings httpsSettings)
    {
        ArgumentNullException.ThrowIfNull(httpsSettings);

        var policy = new HeaderPolicyCollection()
            .AddDefaultApiSecurityHeaders()
            .AddFrameOptionsDeny()
            .AddContentTypeOptionsNoSniff()
            .AddReferrerPolicyNoReferrer()
            .AddContentSecurityPolicy(static csp =>
            {
                csp.AddDefaultSrc().None();
                csp.AddFrameAncestors().None();
            })
            .AddCrossOriginResourcePolicy(static corp => corp.SameOrigin())
            .AddPermissionsPolicyWithDefaultSecureDirectives()
            .RemoveServerHeader()
            .RemoveCustomHeader("X-Powered-By");

        if (httpsSettings.EnableHsts)
        {
            policy.AddStrictTransportSecurityMaxAgeIncludeSubDomains();
        }
        else
        {
            policy.RemoveCustomHeader("Strict-Transport-Security");
        }

        return policy;
    }
}
