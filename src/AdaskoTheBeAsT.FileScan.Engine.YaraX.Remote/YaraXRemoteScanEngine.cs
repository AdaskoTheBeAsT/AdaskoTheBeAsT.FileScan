using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.YaraX.Client.Grpc;
using AdaskoTheBeAsT.YaraX.Client.Http;
using AdaskoTheBeAsT.YaraX.Contracts;
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;

/// <summary>
/// Remote <see cref="IScanEngine"/> calling an external <c>AdaskoTheBeAsT.YaraX.WebApi</c> service
/// over HTTP or gRPC with zero native binaries required on the caller node.
/// </summary>
public sealed class YaraXRemoteScanEngine : IScanEngine
{
    private readonly IYaraXScannerClient? _httpClient;
    private readonly IYaraXGrpcScannerClient? _grpcClient;
    private readonly YaraXRemoteEngineOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _versionLock = new();
    private string? _cachedRulesVersion;
    private DateTimeOffset _cachedVersionExpiresAtUtc;

    public YaraXRemoteScanEngine(
        IYaraXScannerClient httpClient,
        IOptions<YaraXRemoteEngineOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _options = options?.Value
                   ?? new YaraXRemoteEngineOptions
                   {
                       Transport = YaraXRemoteTransport.Http,
                   };
        _timeProvider = timeProvider ?? TimeProvider.System;
        EngineName = NormalizeEngineName(_options.EngineName);
        MaximumFileBytes = Math.Max(1L, _options.MaximumFileBytes);
    }

    public YaraXRemoteScanEngine(
        IYaraXGrpcScannerClient grpcClient,
        IOptions<YaraXRemoteEngineOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(grpcClient);
        _grpcClient = grpcClient;
        _options = options?.Value
                   ?? new YaraXRemoteEngineOptions
                   {
                       Transport = YaraXRemoteTransport.Grpc,
                   };
        _timeProvider = timeProvider ?? TimeProvider.System;
        EngineName = NormalizeEngineName(_options.EngineName);
        MaximumFileBytes = Math.Max(1L, _options.MaximumFileBytes);
    }

    public string EngineName { get; }

    public long MaximumFileBytes { get; }

    public bool SupportsTrustedLocalFilePath => false;

    public async Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        try
        {
            var status = _grpcClient is not null
                ? await _grpcClient.GetRulesStatusAsync(cancellationToken).ConfigureAwait(false)
                : await _httpClient!.GetRulesStatusAsync(cancellationToken).ConfigureAwait(false);

            var versionStr = status.Version.ToString(CultureInfo.InvariantCulture);
            UpdateCachedVersion(versionStr, checkedAt);

            var description = string.Create(
                CultureInfo.InvariantCulture,
                $"Remote YARA-X rules v{status.Version} ({status.RuleCount} rules)");
            return new ScanEngineHealth(
                EngineName: EngineName,
                IsHealthy: true,
                EngineVersion: "yara-x-remote",
                RulesOrDatabaseVersion: versionStr,
                Description: description,
                CheckedAtUtc: checkedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScanEngineHealth(
                EngineName: EngineName,
                IsHealthy: false,
                EngineVersion: "yara-x-remote",
                RulesOrDatabaseVersion: null,
                Description: ex.Message,
                CheckedAtUtc: checkedAt);
        }
    }

    public async Task<ScanEngineResult> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (expectedLength.HasValue
            && expectedLength.Value < 0)
        {
            return BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.LengthMismatch,
                0,
                TimeSpan.Zero,
                "ExpectedLength cannot be negative.");
        }

        if (expectedLength.HasValue
            && expectedLength.Value > MaximumFileBytes)
        {
            return BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                expectedLength.Value,
                TimeSpan.Zero,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Payload length {expectedLength.Value} bytes exceeds maximum {MaximumFileBytes} bytes."));
        }

        var start = Stopwatch.GetTimestamp();
        var yaraOptions = YaraXRemoteResultMapper.ToYaraXOptions(options, _options);
        try
        {
            var result = _grpcClient is not null
                ? await _grpcClient.ScanStreamAsync(source, expectedLength, yaraOptions, cancellationToken)
                    .ConfigureAwait(false)
                : await _httpClient!.ScanStreamAsync(source, expectedLength, yaraOptions, cancellationToken)
                    .ConfigureAwait(false);
            var duration = Stopwatch.GetElapsedTime(start);
            var rulesVersion = await TryGetCachedVersionAsync(cancellationToken).ConfigureAwait(false);
            return YaraXRemoteResultMapper.ToScanEngineResult(EngineName, result, rulesVersion, duration);
        }
        catch (Exception ex)
        {
            return HandleRemoteException(ex, expectedLength ?? 0, Stopwatch.GetElapsedTime(start), cancellationToken);
        }
    }

    public async Task<ScanEngineResult> ScanLocalFileAsync(
        string trustedCanonicalPath,
        long expectedLength,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedCanonicalPath);
        cancellationToken.ThrowIfCancellationRequested();

        if (expectedLength < 0)
        {
            return BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.LengthMismatch,
                0,
                TimeSpan.Zero,
                "ExpectedLength cannot be negative.");
        }

        if (expectedLength > MaximumFileBytes)
        {
            return BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                expectedLength,
                TimeSpan.Zero,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Payload length {expectedLength} bytes exceeds maximum {MaximumFileBytes} bytes."));
        }

        try
        {
            var stream = OpenTrustedLocalReadStream(trustedCanonicalPath);
            await using (stream.ConfigureAwait(false))
            {
                return await ScanStreamAsync(stream, expectedLength, options, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileNotFoundException ex)
        {
            return BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.PayloadNotFound,
                0,
                TimeSpan.Zero,
                ex.Message);
        }
        catch (DirectoryNotFoundException ex)
        {
            return BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.PayloadNotFound,
                0,
                TimeSpan.Zero,
                ex.Message);
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Path traversal",
        Justification = "Only called with server-validated canonical spool or payload-store paths.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Path Tampering Unvalidated File Path",
        Justification = "Only called with server-validated canonical spool or payload-store paths.")]
    private static FileStream OpenTrustedLocalReadStream(string trustedCanonicalPath)
    {
        if (!Path.IsPathFullyQualified(trustedCanonicalPath))
        {
            throw new ArgumentException(
                "Canonical local file path must be fully qualified.",
                nameof(trustedCanonicalPath));
        }

        return new FileStream(
            trustedCanonicalPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static string NormalizeEngineName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? YaraXRemoteEngineOptions.DefaultEngineName : name.Trim();

    private ScanEngineResult HandleRemoteException(
        Exception ex,
        long scannedBytes,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        if (ex is OperationCanceledException
            && cancellationToken.IsCancellationRequested)
        {
            throw ex;
        }

        if (ex is RpcException rpcEx)
        {
            return MapRpcException(rpcEx, scannedBytes, duration);
        }

        if (ex is HttpRequestException httpEx)
        {
            return MapHttpException(httpEx, scannedBytes, duration);
        }

        return ex switch
        {
            InvalidDataException => BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.LengthMismatch,
                scannedBytes,
                duration,
                ex.Message),
            TimeoutException => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanTimeout,
                scannedBytes,
                duration,
                ex.Message),
            ArgumentOutOfRangeException or ArgumentException => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.InvalidScanOptions,
                scannedBytes,
                duration,
                ex.Message),
            _ => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.EngineUnavailable,
                scannedBytes,
                duration,
                ex.Message),
        };
    }

    private ScanEngineResult MapRpcException(
        RpcException ex,
        long scannedBytes,
        TimeSpan duration) =>
        ex.StatusCode switch
        {
            StatusCode.ResourceExhausted => BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                scannedBytes,
                duration,
                ex.Status.Detail),
            StatusCode.DeadlineExceeded => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanTimeout,
                scannedBytes,
                duration,
                ex.Status.Detail),
            StatusCode.Unauthenticated or StatusCode.PermissionDenied => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.AuthenticationFailed,
                scannedBytes,
                duration,
                ex.Status.Detail),
            StatusCode.InvalidArgument => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.InvalidScanOptions,
                scannedBytes,
                duration,
                ex.Status.Detail),
            _ => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.EngineUnavailable,
                scannedBytes,
                duration,
                ex.Status.Detail),
        };

    private ScanEngineResult MapHttpException(
        HttpRequestException ex,
        long scannedBytes,
        TimeSpan duration) =>
        ex.StatusCode switch
        {
            HttpStatusCode.RequestEntityTooLarge => BuildFailureResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                scannedBytes,
                duration,
                ex.Message),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanTimeout,
                scannedBytes,
                duration,
                ex.Message),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.AuthenticationFailed,
                scannedBytes,
                duration,
                ex.Message),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.InvalidScanOptions,
                scannedBytes,
                duration,
                ex.Message),
            _ => BuildFailureResult(
                ScanVerdict.Failed,
                ScanFailureCode.EngineUnavailable,
                scannedBytes,
                duration,
                ex.Message),
        };

    private async Task<string?> TryGetCachedVersionAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_versionLock)
        {
            if (_cachedRulesVersion is not null
                && now < _cachedVersionExpiresAtUtc)
            {
                return _cachedRulesVersion;
            }
        }

        if (!_options.IncludeVersionInResults)
        {
            lock (_versionLock)
            {
                return _cachedRulesVersion;
            }
        }

        try
        {
            var status = _grpcClient is not null
                ? await _grpcClient.GetRulesStatusAsync(cancellationToken).ConfigureAwait(false)
                : await _httpClient!.GetRulesStatusAsync(cancellationToken).ConfigureAwait(false);
            var versionStr = status.Version.ToString(CultureInfo.InvariantCulture);
            UpdateCachedVersion(versionStr, now);
            return versionStr;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            lock (_versionLock)
            {
                return _cachedRulesVersion;
            }
        }
    }

    private void UpdateCachedVersion(
        string version,
        DateTimeOffset now)
    {
        var ttl = _options.VersionCacheDuration > TimeSpan.Zero
            ? _options.VersionCacheDuration
            : TimeSpan.FromMinutes(5);
        lock (_versionLock)
        {
            _cachedRulesVersion = version;
            _cachedVersionExpiresAtUtc = now + ttl;
        }
    }

    private ScanEngineResult BuildFailureResult(
        ScanVerdict verdict,
        ScanFailureCode failureCode,
        long scannedBytes,
        TimeSpan duration,
        string? errorMessage)
    {
        string? cachedVersion;
        lock (_versionLock)
        {
            cachedVersion = _cachedRulesVersion;
        }

        return new ScanEngineResult(
            EngineName: EngineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "yara-x-remote",
            RulesOrDatabaseVersion: cachedVersion,
            Findings: [],
            FailureCode: failureCode,
            Duration: duration,
            ErrorMessage: errorMessage);
    }
}
