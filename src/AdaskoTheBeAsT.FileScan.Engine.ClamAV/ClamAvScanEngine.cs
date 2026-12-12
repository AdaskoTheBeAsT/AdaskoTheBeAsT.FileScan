using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.ClamAV.Client;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Engine.ClamAV;

/// <summary>
/// <see cref="IScanEngine"/> adapter over <see cref="IClamAvClient"/> supporting TCP, TLS, Unix domain socket,
/// and opt-in <c>:ro</c> shared-mount <c>zSCAN</c>/<c>zCONTSCAN</c>.
/// </summary>
public sealed class ClamAvScanEngine
    : IScanEngine,
        IReloadableScanEngine
{
    private readonly IClamAvClient _client;
    private readonly string? _localMountRootWithSep;
    private readonly TimeProvider _timeProvider;

    public ClamAvScanEngine(
        IClamAvClient client,
        IOptions<ClamAvEngineOptions>? engineOptions = null,
        IOptions<ClamAvClientOptions>? clientOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        _client = client;
        _timeProvider = timeProvider ?? TimeProvider.System;
        var opts = engineOptions?.Value ?? new ClamAvEngineOptions();
        EngineName = string.IsNullOrWhiteSpace(opts.EngineName)
            ? ClamAvEngineOptions.DefaultEngineName
            : opts.EngineName.Trim();

        var localMountRoot = ResolveLocalMountRoot(opts, clientOptions?.Value);
        if (!string.IsNullOrWhiteSpace(localMountRoot))
        {
            var fullRoot = Path.GetFullPath(localMountRoot.Trim());
            _localMountRootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
        }
    }

    public string EngineName { get; }

    public long MaximumFileBytes => _client.MaximumFileBytes;

    public bool SupportsTrustedLocalFilePath => _localMountRootWithSep is not null;

    public async Task<ScanEngineHealth> ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _client.ReloadAsync(cancellationToken).ConfigureAwait(false);
        return await CheckHealthAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        try
        {
            var status = await _client.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
            return new ScanEngineHealth(
                EngineName: EngineName,
                IsHealthy: status.IsHealthy,
                EngineVersion: status.Version?.EngineVersion,
                RulesOrDatabaseVersion: status.Version?.SignatureDatabaseVersion,
                Description: status.ErrorMessage ?? status.Version?.RawVersion,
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

        using var linkedCts = CreateEffectiveTimeoutCts(options, cancellationToken);
        try
        {
            var result = await _client
                .ScanStreamAsync(source, expectedLength, linkedCts.Token)
                .ConfigureAwait(false);
            return ClamAvResultMapper.ToScanEngineResult(EngineName, result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                 && linkedCts.IsCancellationRequested)
        {
            return BuildErrorResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanTimeout,
                expectedLength ?? 0,
                "ClamAV scan exceeded requested timeout.");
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
            return BuildErrorResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.LengthMismatch,
                0,
                "ExpectedLength cannot be negative.");
        }

        if (expectedLength > MaximumFileBytes)
        {
            return BuildErrorResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                expectedLength,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Payload length {expectedLength} bytes exceeds maximum {MaximumFileBytes} bytes."));
        }

        if (TryGetLocalMountRelativePath(trustedCanonicalPath, out var relativePath))
        {
            return await ScanViaLocalMountAsync(relativePath, expectedLength, options, cancellationToken)
                .ConfigureAwait(false);
        }

        return await StreamLocalFileAsync(trustedCanonicalPath, expectedLength, options, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string? ResolveLocalMountRoot(
        ClamAvEngineOptions engineOptions,
        ClamAvClientOptions? clientOptions)
    {
        if (!string.IsNullOrWhiteSpace(engineOptions.LocalMountRootDirectory))
        {
            return engineOptions.LocalMountRootDirectory;
        }

        if (clientOptions?.LocalMount is { Enabled: true } mount)
        {
            return mount.LocalRootDirectory;
        }

        return null;
    }

    private static CancellationTokenSource CreateEffectiveTimeoutCts(
        ScanEngineOptions? options,
        CancellationToken cancellationToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options?.TimeoutSeconds is > 0)
        {
            linked.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds.Value));
        }

        return linked;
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

    private async Task<ScanEngineResult> ScanViaLocalMountAsync(
        string relativePath,
        long expectedLength,
        ScanEngineOptions? options,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CreateEffectiveTimeoutCts(options, cancellationToken);
        try
        {
            var localResult = await _client
                .ScanLocalFileAsync(relativePath, expectedLength, linkedCts.Token)
                .ConfigureAwait(false);
            return ClamAvResultMapper.ToScanEngineResult(EngineName, localResult);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                 && linkedCts.IsCancellationRequested)
        {
            return BuildErrorResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanTimeout,
                expectedLength,
                "ClamAV local mount scan exceeded requested timeout.");
        }
    }

    private async Task<ScanEngineResult> StreamLocalFileAsync(
        string trustedCanonicalPath,
        long expectedLength,
        ScanEngineOptions? options,
        CancellationToken cancellationToken)
    {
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
            return BuildErrorResult(ScanVerdict.Failed, ScanFailureCode.PayloadNotFound, 0, ex.Message);
        }
        catch (DirectoryNotFoundException ex)
        {
            return BuildErrorResult(ScanVerdict.Failed, ScanFailureCode.PayloadNotFound, 0, ex.Message);
        }
    }

    private ScanEngineResult BuildErrorResult(
        ScanVerdict verdict,
        ScanFailureCode failureCode,
        long scannedBytes,
        string errorMessage) =>
        new(
            EngineName: EngineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: null,
            RulesOrDatabaseVersion: null,
            Findings: [],
            FailureCode: failureCode,
            ErrorMessage: errorMessage);

    private bool TryGetLocalMountRelativePath(
        string canonicalPath,
        out string relativePath)
    {
        if (_localMountRootWithSep is null)
        {
            relativePath = string.Empty;
            return false;
        }

        var fullPath = Path.GetFullPath(canonicalPath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullPath.StartsWith(_localMountRootWithSep, comparison))
        {
            relativePath = string.Empty;
            return false;
        }

        relativePath = fullPath[_localMountRootWithSep.Length..];
        return !string.IsNullOrWhiteSpace(relativePath);
    }
}
