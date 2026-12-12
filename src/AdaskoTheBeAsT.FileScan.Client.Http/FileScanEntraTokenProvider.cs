using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public sealed class FileScanEntraTokenProvider(IOptionsMonitor<FileScanClientOptions> optionsMonitor)
    : IFileScanAccessTokenProvider
{
    private readonly IOptionsMonitor<FileScanClientOptions> _optionsMonitor =
        optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));

    private readonly Lock _lock = new();
    private IConfidentialClientApplication? _confidentialClient;
    private string? _cachedKey;
    private DefaultAzureCredential? _managedIdentityCredential;

    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var auth = _optionsMonitor.CurrentValue.Authentication;
        if (!auth.Enabled)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(auth.StaticBearerToken))
        {
            return auth.StaticBearerToken.Trim();
        }

        if (string.IsNullOrWhiteSpace(auth.Scope))
        {
            throw new InvalidOperationException(
                "FileScanClient:Authentication:Scope is required when authentication is enabled.");
        }

        var scope = auth.Scope.Trim();
        if (auth.UseManagedIdentity)
        {
            var credential = GetOrCreateManagedIdentityCredential(auth.ManagedIdentityClientId);
            var token = await credential
                .GetTokenAsync(new TokenRequestContext([scope]), cancellationToken)
                .ConfigureAwait(false);
            return token.Token;
        }

        var app = GetOrCreateConfidentialClient(auth);
        var result = await app
            .AcquireTokenForClient([scope])
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
        return result.AccessToken;
    }

    private DefaultAzureCredential GetOrCreateManagedIdentityCredential(string? clientId)
    {
        lock (_lock)
        {
            _managedIdentityCredential ??= new DefaultAzureCredential(
                new DefaultAzureCredentialOptions
                {
                    ManagedIdentityClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim(),
                });
            return _managedIdentityCredential;
        }
    }

    private IConfidentialClientApplication GetOrCreateConfidentialClient(FileScanClientAuthenticationOptions auth)
    {
        if (string.IsNullOrWhiteSpace(auth.ClientId)
            || string.IsNullOrWhiteSpace(auth.ClientSecret))
        {
            throw new InvalidOperationException(
                "FileScanClient:Authentication requires ClientId and ClientSecret when UseManagedIdentity is false.");
        }

        var authority = auth.ResolveAuthorityUri();
        var key = $"{authority}|{auth.ClientId.Trim()}";
        lock (_lock)
        {
            if (_confidentialClient is not null
                && string.Equals(_cachedKey, key, StringComparison.Ordinal))
            {
                return _confidentialClient;
            }

            _confidentialClient = ConfidentialClientApplicationBuilder
                .Create(auth.ClientId.Trim())
                .WithClientSecret(auth.ClientSecret)
                .WithAuthority(authority)
                .Build();
            _cachedKey = key;
            return _confidentialClient;
        }
    }
}
