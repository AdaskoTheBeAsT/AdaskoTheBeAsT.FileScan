using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.YaraX.Contracts;
using AdaskoTheBeAsT.YaraX.Interop;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX;

/// <summary>
/// In-process <see cref="IScanEngine"/> adapter backed by <see cref="IYaraXScannerService"/>.
/// Supports zero-copy native memory-mapped scanning for trusted canonical local file paths.
/// </summary>
public sealed class YaraXScanEngine
    : IScanEngine,
        IReloadableScanEngine
{
    private readonly IYaraXScannerService _scannerService;
    private readonly YaraXEngineOptions _options;
    private readonly TimeProvider _timeProvider;

    public YaraXScanEngine(
        IYaraXScannerService scannerService,
        IOptions<YaraXEngineOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scannerService);

        _scannerService = scannerService;
        _options = options?.Value ?? new YaraXEngineOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        EngineName = string.IsNullOrWhiteSpace(_options.EngineName)
            ? YaraXEngineOptions.DefaultEngineName
            : _options.EngineName.Trim();
    }

    public string EngineName { get; }

    public long MaximumFileBytes => _scannerService.MaximumFileBytes;

    public bool SupportsTrustedLocalFilePath => true;

    public Task<ScanEngineHealth> ReloadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = _scannerService.ReloadRules();
        return CheckHealthAsync(cancellationToken);
    }

    public Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var checkedAt = _timeProvider.GetUtcNow();
        try
        {
            var status = _scannerService.GetRulesStatus();
            var rulesVersion = status.Version.ToString(CultureInfo.InvariantCulture);
            var description = string.Create(
                CultureInfo.InvariantCulture,
                $"Rules v{status.Version} ({status.RuleCount} rules) from {status.SourceDescription}");
            return Task.FromResult(
                new ScanEngineHealth(
                    EngineName: EngineName,
                    IsHealthy: true,
                    EngineVersion: "yara-x",
                    RulesOrDatabaseVersion: rulesVersion,
                    Description: description,
                    CheckedAtUtc: checkedAt));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(
                new ScanEngineHealth(
                    EngineName: EngineName,
                    IsHealthy: false,
                    EngineVersion: "yara-x",
                    RulesOrDatabaseVersion: null,
                    Description: ex.Message,
                    CheckedAtUtc: checkedAt));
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
        var yaraOptions = YaraXResultMapper.ToYaraXOptions(options, _options);
        try
        {
            var result = await _scannerService
                .ScanStreamAsync(source, expectedLength, yaraOptions, cancellationToken)
                .ConfigureAwait(false);
            var duration = Stopwatch.GetElapsedTime(start);
            return YaraXResultMapper.ToScanEngineResult(EngineName, result, TryGetRulesVersion(), duration);
        }
        catch (Exception ex)
        {
            return HandleScanException(ex, expectedLength ?? 0, Stopwatch.GetElapsedTime(start), cancellationToken);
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

        var start = Stopwatch.GetTimestamp();
        var yaraOptions = YaraXResultMapper.ToYaraXOptions(options, _options);
        try
        {
            var result = await _scannerService
                .ScanFileAsync(trustedCanonicalPath, yaraOptions, cancellationToken)
                .ConfigureAwait(false);
            var duration = Stopwatch.GetElapsedTime(start);
            var mapped = YaraXResultMapper.ToScanEngineResult(EngineName, result, TryGetRulesVersion(), duration);
            if (mapped.Verdict == ScanVerdict.Clean
                && mapped.ScannedBytes != expectedLength)
            {
                return BuildFailureResult(
                    ScanVerdict.Incomplete,
                    ScanFailureCode.LengthMismatch,
                    mapped.ScannedBytes,
                    duration,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"YARA-X scanned {mapped.ScannedBytes} bytes, expected {expectedLength} bytes."));
            }

            return mapped;
        }
        catch (Exception ex)
        {
            return HandleScanException(ex, expectedLength, Stopwatch.GetElapsedTime(start), cancellationToken);
        }
    }

    private static (ScanVerdict Verdict, ScanFailureCode FailureCode) ClassifyScanException(Exception ex) =>
        ex switch
        {
            YaraXPayloadTooLargeException => (ScanVerdict.Incomplete, ScanFailureCode.PayloadTooLarge),
            InvalidDataException => (ScanVerdict.Incomplete, ScanFailureCode.LengthMismatch),
            FileNotFoundException or DirectoryNotFoundException =>
                (ScanVerdict.Failed, ScanFailureCode.PayloadNotFound),
            YaraXException { ResultCode: YaraXResultCode.ScanTimeout } => (ScanVerdict.Incomplete,
                ScanFailureCode.ScanTimeout),
            YaraXException { ResultCode: YaraXResultCode.InvalidArgument } => (ScanVerdict.Failed,
                ScanFailureCode.InvalidScanOptions),
            TimeoutException => (ScanVerdict.Incomplete, ScanFailureCode.ScanTimeout),
            _ => (ScanVerdict.Failed, ScanFailureCode.ScanError),
        };

    private ScanEngineResult HandleScanException(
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

        if (ex is YaraXStagingBusyException stagingBusy)
        {
            throw new FileScanStagingBusyException(
                stagingBusy.RequestedBytes,
                stagingBusy.AvailableBytes,
                stagingBusy.ActiveSpools,
                stagingBusy.MaxConcurrentSpools);
        }

        var (verdict, failureCode) = ClassifyScanException(ex);
        return BuildFailureResult(verdict, failureCode, scannedBytes, duration, ex.Message);
    }

    private ScanEngineResult BuildFailureResult(
        ScanVerdict verdict,
        ScanFailureCode failureCode,
        long scannedBytes,
        TimeSpan duration,
        string? errorMessage) =>
        new(
            EngineName: EngineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "yara-x",
            RulesOrDatabaseVersion: TryGetRulesVersion(),
            Findings: [],
            FailureCode: failureCode,
            Duration: duration,
            ErrorMessage: errorMessage);

    private string? TryGetRulesVersion()
    {
        try
        {
            return _scannerService.GetRulesStatus().Version.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
