using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

public sealed class FileScanScannerClient(
    HttpClient httpClient,
    IOptionsMonitor<FileScanClientOptions> optionsMonitor)
    : IFileScanScannerClient
{
    internal const string EnginesStatusEndpointPath = "api/v1/filescan/engines/status";
    internal const string ScanStreamEndpointPath = "api/v1/filescan/scan";
    internal const string ScanBytesEndpointPath = "api/v1/filescan/scan/bytes";
    internal const string ScanReferenceEndpointPath = "api/v1/filescan/scan/reference";

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    private readonly IOptionsMonitor<FileScanClientOptions> _optionsMonitor =
        optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));

    public async Task<EnginesStatusResponse> GetEnginesStatusAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUri(EnginesStatusEndpointPath));
        request.Options.Set(FileScanHttpRequestOptions.AllowRetryKey, value: true);

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);

        return await response.Content
                   .ReadFromJsonAsync(FileScanJsonSerializerContext.Default.EnginesStatusResponse, cancellationToken)
                   .ConfigureAwait(false)
               ?? throw new InvalidOperationException(
                   "Response content from FileScan engines/status endpoint was null.");
    }

    public async Task<ScanResponse> ScanBytesAsync(
        ReadOnlyMemory<byte> data,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new ScanBytesRequest
        {
            Data = data.ToArray(),
            Options = options,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUri(ScanBytesEndpointPath))
        {
            Content = JsonContent.Create(payload, FileScanJsonSerializerContext.Default.ScanBytesRequest),
        };
        request.Options.Set(FileScanHttpRequestOptions.AllowRetryKey, value: true);

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);

        return await response.Content
                   .ReadFromJsonAsync(FileScanJsonSerializerContext.Default.ScanResponse, cancellationToken)
                   .ConfigureAwait(false)
               ?? throw new InvalidOperationException("Response content from FileScan scan/bytes endpoint was null.");
    }

    public async Task<ScanResponse> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var uri = BuildEndpointUri(AppendOptionsQuery(ScanStreamEndpointPath, options));
        using var streamContent = new NonDisposingStreamContent(source, expectedLength);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = streamContent,
        };
        request.Options.Set(FileScanHttpRequestOptions.AllowRetryKey, value: false);

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);

        return await response.Content
                   .ReadFromJsonAsync(FileScanJsonSerializerContext.Default.ScanResponse, cancellationToken)
                   .ConfigureAwait(false)
               ?? throw new InvalidOperationException("Response content from FileScan scan endpoint was null.");
    }

    public async Task<ReferenceScanResult> ScanReferenceAsync(
        ScanReferenceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUri(ScanReferenceEndpointPath))
        {
            Content = JsonContent.Create(request, FileScanJsonSerializerContext.Default.ScanReferenceRequest),
        };
        httpRequest.Options.Set(FileScanHttpRequestOptions.AllowRetryKey, value: true);

        using var response = await _httpClient
            .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);

        return await response.Content
                   .ReadFromJsonAsync(FileScanJsonSerializerContext.Default.ReferenceScanResult, cancellationToken)
                   .ConfigureAwait(false)
               ?? throw new InvalidOperationException(
                   "Response content from FileScan scan/reference endpoint was null.");
    }

    private static string AppendOptionsQuery(
        string basePath,
        ScanEngineOptions? options)
    {
        if (options is null)
        {
            return basePath;
        }

        var parts = new List<string>(6);
        if (options.TimeoutSeconds.HasValue)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"timeoutSeconds={options.TimeoutSeconds.Value}"));
        }

        if (options.IncludeTags.HasValue)
        {
            parts.Add($"includeTags={(options.IncludeTags.Value ? "true" : "false")}");
        }

        if (options.IncludeMetadata.HasValue)
        {
            parts.Add($"includeMetadata={(options.IncludeMetadata.Value ? "true" : "false")}");
        }

        if (options.IncludePatterns.HasValue)
        {
            parts.Add($"includePatterns={(options.IncludePatterns.Value ? "true" : "false")}");
        }

        if (options.FastScan.HasValue)
        {
            parts.Add($"fastScan={(options.FastScan.Value ? "true" : "false")}");
        }

        if (options.MaxMatchesPerPattern.HasValue)
        {
            parts.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"maxMatchesPerPattern={options.MaxMatchesPerPattern.Value}"));
        }

        return parts.Count > 0 ? $"{basePath}?{string.Join('&', parts)}" : basePath;
    }

    private static async Task EnsureSuccessOrThrowAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var message = string.IsNullOrWhiteSpace(body)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"FileScan HTTP request failed with status {(int)response.StatusCode}.")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"FileScan HTTP request failed with status {(int)response.StatusCode}: {body}");
        throw new HttpRequestException(message, inner: null, response.StatusCode);
    }

    private Uri BuildEndpointUri(string relativePath)
    {
        if (_httpClient.BaseAddress is not null)
        {
            return new Uri(relativePath, UriKind.Relative);
        }

        var url = _optionsMonitor.CurrentValue.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException(
                "FileScanClient:Url must be configured when HttpClient.BaseAddress is null.");
        }

        return new Uri($"{url.TrimEnd('/')}/{relativePath}", UriKind.Absolute);
    }
}
