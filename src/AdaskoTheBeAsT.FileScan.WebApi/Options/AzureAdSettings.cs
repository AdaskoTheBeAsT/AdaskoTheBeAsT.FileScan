using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class AzureAdSettings
{
    public const string SectionName = "AzureAd";

    public const string DefaultInstance = "https://login.microsoftonline.com/";

    private const string DefaultAdminClaim = "FileScan.Admin";

    [SuppressMessage(
        "Design",
        "CA1056:URI-like properties should not be strings",
        Justification = "Configuration binding uses string URLs.")]
    [SuppressMessage(
        "Major Code Smell",
        "S3996:URI properties should not be strings",
        Justification = "Configuration binding uses string URLs.")]
    public string Instance { get; set; } = DefaultInstance;

    public string TenantId { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    public IList<string> ValidAudiences { get; } = [];

    public bool DisableInboundClaimsMapping { get; set; } = true;

    public bool ValidateIssuer { get; set; } = true;

    public bool ValidateAudience { get; set; } = true;

    public bool ValidateLifetime { get; set; } = true;

    public bool RequireHttpsMetadata { get; set; } = true;

    public bool AllowV1Tokens { get; set; }

    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(2);

    public IList<string> ScanRoles { get; set; } = ["FileScan.Scan", DefaultAdminClaim];

    public IList<string> AdminRoles { get; set; } = [DefaultAdminClaim];

    public IList<string> ScanScopes { get; set; } = ["FileScan.Scan", DefaultAdminClaim];

    public IList<string> AdminScopes { get; set; } = [DefaultAdminClaim];

    public IList<string> AllowedClientIds { get; } = [];
}
