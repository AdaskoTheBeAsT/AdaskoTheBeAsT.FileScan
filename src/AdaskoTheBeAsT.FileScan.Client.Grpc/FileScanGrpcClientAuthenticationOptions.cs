using System;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public sealed class FileScanGrpcClientAuthenticationOptions
{
    public bool Enabled { get; set; }

    public string Authority { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string? ClientSecret { get; set; }

    public bool UseManagedIdentity { get; set; }

    public string? ManagedIdentityClientId { get; set; }

    public string Scope { get; set; } = string.Empty;

    public string? StaticBearerToken { get; set; }

    public Uri ResolveAuthorityUri()
    {
        if (!string.IsNullOrWhiteSpace(Authority))
        {
            return new Uri(Authority.Trim(), UriKind.Absolute);
        }

        if (!string.IsNullOrWhiteSpace(TenantId))
        {
            return new Uri($"https://login.microsoftonline.com/{TenantId.Trim()}", UriKind.Absolute);
        }

        throw new InvalidOperationException(
            "FileScanGrpcClient:Authentication requires either Authority or TenantId when using client credentials.");
    }
}
