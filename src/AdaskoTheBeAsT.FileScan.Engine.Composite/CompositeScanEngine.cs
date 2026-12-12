using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace AdaskoTheBeAsT.FileScan.Engine.Composite;

/// <summary>
/// Parallel multi-engine <see cref="IScanEngine"/> executing all configured child engines concurrently
/// over a single downloaded or spooled payload with fail-closed unanimous-clean aggregation.
/// </summary>
public sealed class CompositeScanEngine : IScanEngine
{
    private readonly IReadOnlyList<IScanEngine> _engines;
    private readonly FileScanSpoolManager _spoolManager;
    private readonly CompositeEngineOptions _options;
    private readonly TimeProvider _timeProvider;

    public CompositeScanEngine(
        IEnumerable<IScanEngine> engines,
        FileScanSpoolManager? spoolManager = null,
        IOptions<CompositeEngineOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(engines);

        var list = engines.Where(static e => e is not null).ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException(
                "CompositeScanEngine requires at least one child IScanEngine.",
                nameof(engines));
        }

        _engines = list;
        _spoolManager = spoolManager ?? new FileScanSpoolManager();
        _options = options?.Value ?? new CompositeEngineOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        EngineName = string.IsNullOrWhiteSpace(_options.EngineName)
            ? CompositeEngineOptions.DefaultEngineName
            : _options.EngineName.Trim();
        MaximumFileBytes = _engines.Min(static e => e.MaximumFileBytes);
        SupportsTrustedLocalFilePath = _engines.Any(static e => e.SupportsTrustedLocalFilePath);
    }

    public string EngineName { get; }

    public long MaximumFileBytes { get; }

    public bool SupportsTrustedLocalFilePath { get; }

    public IReadOnlyList<IScanEngine> ChildEngines => _engines;

    public async Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        var tasks = _engines.Select(e => CheckChildHealthSafelyAsync(e, cancellationToken)).ToArray();
        var statuses = await Task.WhenAll(tasks).ConfigureAwait(false);

        var allHealthy = statuses.All(static s => s.IsHealthy);
        var versions = new StringBuilder();
        var descriptions = new List<string>(statuses.Length);
        foreach (var status in statuses)
        {
            AppendEngineVersion(versions, status.EngineName, status.RulesOrDatabaseVersion);
            var healthWord = status.IsHealthy ? "healthy" : "unhealthy";
            var detail = string.IsNullOrWhiteSpace(status.Description) ? string.Empty : $" ({status.Description})";
            descriptions.Add(string.Create(CultureInfo.InvariantCulture, $"{status.EngineName}={healthWord}{detail}"));
        }

        return new ScanEngineHealth(
            EngineName: EngineName,
            IsHealthy: allHealthy,
            EngineVersion: "composite",
            RulesOrDatabaseVersion: versions.Length > 0 ? versions.ToString() : null,
            Description: string.Join("; ", descriptions),
            CheckedAtUtc: checkedAt);
    }

    public async Task<ScanEngineResult> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (TryValidateDeclaredLength(expectedLength, out var lengthError))
        {
            return lengthError!;
        }

        var start = Stopwatch.GetTimestamp();
        if (_engines.Count == 1)
        {
            var single = await _engines[0]
                .ScanStreamAsync(source, expectedLength, options, cancellationToken)
                .ConfigureAwait(false);
            return AggregateResults([single], single.ScannedBytes, Stopwatch.GetElapsedTime(start));
        }

        var threshold = Math.Max(0, _options.InMemoryThresholdBytes);
        var staged = await StagePayloadOnceAsync(source, expectedLength, threshold, start, cancellationToken)
            .ConfigureAwait(false);
        if (staged.Failure is not null)
        {
            return staged.Failure;
        }

        if (staged.Buffer is not null)
        {
            return await ExecuteOverMemoryBufferAsync(staged.Buffer, staged.Length, options, start, cancellationToken)
                .ConfigureAwait(false);
        }

        using var spoolLease = staged.SpoolLease
                               ?? throw new InvalidOperationException(
                                   "Staging returned neither memory buffer nor spool lease.");
        return await ExecuteOverLocalFileAsync(
                spoolLease.FilePath,
                spoolLease.Length,
                options,
                start,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ScanEngineResult> ScanLocalFileAsync(
        string trustedCanonicalPath,
        long expectedLength,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedCanonicalPath);
        cancellationToken.ThrowIfCancellationRequested();

        if (TryValidateDeclaredLength(expectedLength, out var lengthError))
        {
            return lengthError!;
        }

        var start = Stopwatch.GetTimestamp();
        if (_engines.Count == 1)
        {
            var single = await _engines[0]
                .ScanLocalFileAsync(trustedCanonicalPath, expectedLength, options, cancellationToken)
                .ConfigureAwait(false);
            return AggregateResults([single], single.ScannedBytes, Stopwatch.GetElapsedTime(start));
        }

        return await ExecuteOverLocalFileAsync(trustedCanonicalPath, expectedLength, options, start, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void AppendEngineVersion(
        StringBuilder builder,
        string? engineName,
        string? version)
    {
        if (string.IsNullOrWhiteSpace(engineName))
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append(',');
        }

        builder.Append(engineName.Trim());
        if (!string.IsNullOrWhiteSpace(version))
        {
            builder.Append(':');
            builder.Append(version.Trim());
        }
    }

    private static async Task<ScanEngineHealth> CheckChildHealthSafelyAsync(
        IScanEngine engine,
        CancellationToken cancellationToken)
    {
        try
        {
            return await engine.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScanEngineHealth(
                EngineName: engine.EngineName,
                IsHealthy: false,
                Description: ex.Message);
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
    private static SafeFileHandle OpenSharedReadHandle(string canonicalPath)
    {
        if (!Path.IsPathFullyQualified(canonicalPath))
        {
            throw new ArgumentException("Canonical local file path must be fully qualified.", nameof(canonicalPath));
        }

        return File.OpenHandle(
            canonicalPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    private bool TryValidateDeclaredLength(
        long? expectedLength,
        out ScanEngineResult? error)
    {
        if (!expectedLength.HasValue)
        {
            error = null;
            return false;
        }

        if (expectedLength.Value < 0)
        {
            error = BuildCompositeErrorResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.LengthMismatch,
                0,
                TimeSpan.Zero,
                "ExpectedLength cannot be negative.");
            return true;
        }

        if (expectedLength.Value > MaximumFileBytes)
        {
            error = BuildCompositeErrorResult(
                ScanVerdict.Incomplete,
                ScanFailureCode.PayloadTooLarge,
                expectedLength.Value,
                TimeSpan.Zero,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Payload length {expectedLength.Value} bytes exceeds composite maximum {MaximumFileBytes} bytes."));
            return true;
        }

        error = null;
        return false;
    }

    private async Task<StagedPayload> StagePayloadOnceAsync(
        Stream source,
        long? expectedLength,
        int inMemoryThreshold,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        if (expectedLength.HasValue
            && expectedLength.Value > inMemoryThreshold)
        {
            return await SpoolDirectlyAsync(source, expectedLength, startTimestamp, cancellationToken)
                .ConfigureAwait(false);
        }

        var initialCapacity = expectedLength.HasValue ? (int)Math.Min(expectedLength.Value, inMemoryThreshold) : 0;
        var memory = new MemoryStream(initialCapacity);
        await using (memory.ConfigureAwait(false))
        {
            return await BufferOrSpillAsync(
                    memory,
                    source,
                    expectedLength,
                    inMemoryThreshold,
                    startTimestamp,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<StagedPayload> BufferOrSpillAsync(
        MemoryStream memory,
        Stream source,
        long? expectedLength,
        int inMemoryThreshold,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        var copyBuffer = new byte[Math.Min(128 * 1024, Math.Max(4096, inMemoryThreshold + 1))];
        long totalRead = 0;

        while (true)
        {
            var remainingToThreshold = (inMemoryThreshold + 1L) - totalRead;
            var toRead = (int)Math.Min(copyBuffer.Length, remainingToThreshold);
            var read = await source.ReadAsync(copyBuffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > MaximumFileBytes)
            {
                return StagedPayload.FromFailure(
                    BuildCompositeErrorResult(
                        ScanVerdict.Incomplete,
                        ScanFailureCode.PayloadTooLarge,
                        totalRead,
                        Stopwatch.GetElapsedTime(startTimestamp),
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Payload exceeded composite maximum {MaximumFileBytes} bytes.")));
            }

            await memory.WriteAsync(copyBuffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (totalRead > inMemoryThreshold)
            {
                memory.Position = 0;
                return await SpillMemoryAndRemainderToSpoolAsync(
                        memory,
                        source,
                        expectedLength,
                        startTimestamp,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (expectedLength.HasValue
            && totalRead != expectedLength.Value)
        {
            return StagedPayload.FromFailure(
                BuildCompositeErrorResult(
                    ScanVerdict.Incomplete,
                    ScanFailureCode.LengthMismatch,
                    totalRead,
                    Stopwatch.GetElapsedTime(startTimestamp),
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Stream yielded {totalRead} bytes, expected {expectedLength.Value} bytes.")));
        }

        return StagedPayload.FromMemory(memory.ToArray(), (int)totalRead);
    }

    [SuppressMessage(
        "IDisposableAnalyzers.Correctness",
        "IDISP001:Dispose created",
        Justification =
            "Ownership of SpooledPayloadLease transfers to caller via StagedPayload and is disposed in ScanStreamAsync.")]
    private async Task<StagedPayload> SpoolDirectlyAsync(
        Stream source,
        long? expectedLength,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        try
        {
            var lease = await _spoolManager
                .SpoolAsync(source, expectedLength, MaximumFileBytes, cancellationToken)
                .ConfigureAwait(false);
            return StagedPayload.FromSpool(lease);
        }
        catch (FileScanPayloadTooLargeException ex)
        {
            return StagedPayload.FromFailure(
                BuildCompositeErrorResult(
                    ScanVerdict.Incomplete,
                    ScanFailureCode.PayloadTooLarge,
                    ex.ActualBytes > 0 ? ex.ActualBytes : expectedLength ?? 0,
                    Stopwatch.GetElapsedTime(startTimestamp),
                    ex.Message));
        }
        catch (InvalidDataException ex)
        {
            return StagedPayload.FromFailure(
                BuildCompositeErrorResult(
                    ScanVerdict.Incomplete,
                    ScanFailureCode.LengthMismatch,
                    expectedLength ?? 0,
                    Stopwatch.GetElapsedTime(startTimestamp),
                    ex.Message));
        }
    }

    private async Task<StagedPayload> SpillMemoryAndRemainderToSpoolAsync(
        MemoryStream prefix,
        Stream remainder,
        long? expectedLength,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        var combined = new ConcatenatedReadStream(prefix, remainder);
        await using (combined.ConfigureAwait(false))
        {
            return await SpoolDirectlyAsync(combined, expectedLength, startTimestamp, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<ScanEngineResult> ExecuteOverMemoryBufferAsync(
        byte[] buffer,
        int length,
        ScanEngineOptions? options,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        using var siblingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var completed = await RunAllMemoryChildrenAsync(buffer, length, options, siblingCts, cancellationToken)
            .ConfigureAwait(false);
        return AggregateResults(completed, length, Stopwatch.GetElapsedTime(startTimestamp));
    }

    private Task<ScanEngineResult?[]> RunAllMemoryChildrenAsync(
        byte[] buffer,
        int length,
        ScanEngineOptions? options,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken)
    {
        var tasks = new Task<ScanEngineResult?>[_engines.Count];
        for (var i = 0; i < _engines.Count; i++)
        {
            tasks[i] = RunChildOverMemoryAsync(_engines[i], buffer, length, options, siblingCts, callerToken);
        }

        return Task.WhenAll(tasks);
    }

    private async Task<ScanEngineResult> ExecuteOverLocalFileAsync(
        string canonicalPath,
        long length,
        ScanEngineOptions? options,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        var needsStreamHandle = _engines.Any(static e => !e.SupportsTrustedLocalFilePath);
        if (!needsStreamHandle)
        {
            using var directCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var directResults = await RunAllLocalFileChildrenAsync(
                    canonicalPath,
                    sharedHandle: null,
                    length,
                    options,
                    directCts,
                    cancellationToken)
                .ConfigureAwait(false);
            return AggregateResults(directResults, length, Stopwatch.GetElapsedTime(startTimestamp));
        }

        try
        {
            using var sharedHandle = OpenSharedReadHandle(canonicalPath);
            using var siblingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var completed = await RunAllLocalFileChildrenAsync(
                    canonicalPath,
                    sharedHandle,
                    length,
                    options,
                    siblingCts,
                    cancellationToken)
                .ConfigureAwait(false);
            return AggregateResults(completed, length, Stopwatch.GetElapsedTime(startTimestamp));
        }
        catch (FileNotFoundException ex)
        {
            return BuildCompositeErrorResult(
                ScanVerdict.Failed,
                ScanFailureCode.PayloadNotFound,
                0,
                Stopwatch.GetElapsedTime(startTimestamp),
                ex.Message);
        }
        catch (DirectoryNotFoundException ex)
        {
            return BuildCompositeErrorResult(
                ScanVerdict.Failed,
                ScanFailureCode.PayloadNotFound,
                0,
                Stopwatch.GetElapsedTime(startTimestamp),
                ex.Message);
        }
    }

    private Task<ScanEngineResult?[]> RunAllLocalFileChildrenAsync(
        string canonicalPath,
        SafeFileHandle? sharedHandle,
        long length,
        ScanEngineOptions? options,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken)
    {
        var tasks = new Task<ScanEngineResult?>[_engines.Count];
        for (var i = 0; i < _engines.Count; i++)
        {
            var engine = _engines[i];
            tasks[i] = engine.SupportsTrustedLocalFilePath
                ? RunChildOverLocalPathAsync(engine, canonicalPath, length, options, siblingCts, callerToken)
                : RunChildOverHandleAsync(engine, sharedHandle!, length, options, siblingCts, callerToken);
        }

        return Task.WhenAll(tasks);
    }

    private async Task<ScanEngineResult?> RunChildOverMemoryAsync(
        IScanEngine engine,
        byte[] buffer,
        int length,
        ScanEngineOptions? options,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken)
    {
        var view = new MemoryStream(buffer, 0, length, writable: false);
        await using (view.ConfigureAwait(false))
        {
            return await ExecuteChildCoreAsync(
                    engine,
                    ct => engine.ScanStreamAsync(view, length, options, ct),
                    length,
                    siblingCts,
                    callerToken)
                .ConfigureAwait(false);
        }
    }

    private Task<ScanEngineResult?> RunChildOverLocalPathAsync(
        IScanEngine engine,
        string canonicalPath,
        long length,
        ScanEngineOptions? options,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken) =>
        ExecuteChildCoreAsync(
            engine,
            ct => engine.ScanLocalFileAsync(canonicalPath, length, options, ct),
            length,
            siblingCts,
            callerToken);

    private async Task<ScanEngineResult?> RunChildOverHandleAsync(
        IScanEngine engine,
        SafeFileHandle sharedHandle,
        long length,
        ScanEngineOptions? options,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken)
    {
        var view = new RandomAccessReadStream(sharedHandle, length);
        await using (view.ConfigureAwait(false))
        {
            return await ExecuteChildCoreAsync(
                    engine,
                    ct => engine.ScanStreamAsync(view, length, options, ct),
                    length,
                    siblingCts,
                    callerToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<ScanEngineResult?> ExecuteChildCoreAsync(
        IScanEngine engine,
        Func<CancellationToken, Task<ScanEngineResult>> invoke,
        long length,
        CancellationTokenSource siblingCts,
        CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        var childStart = Stopwatch.GetTimestamp();
        try
        {
            var result = await invoke(siblingCts.Token).ConfigureAwait(false);
            if (result.Verdict == ScanVerdict.Infected
                || (_options.CancelOnFirstNonClean && result.Verdict != ScanVerdict.Clean))
            {
                await siblingCts.CancelAsync().ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (siblingCts.IsCancellationRequested)
        {
            return null;
        }
        catch (FileScanStagingBusyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScanEngineResult(
                EngineName: engine.EngineName,
                Verdict: ScanVerdict.Failed,
                ScannedBytes: length,
                EngineVersion: null,
                RulesOrDatabaseVersion: null,
                Findings: [],
                FailureCode: ScanFailureCode.ScanError,
                Duration: Stopwatch.GetElapsedTime(childStart),
                ErrorMessage: ex.Message);
        }
    }

    private ScanEngineResult AggregateResults(
        IReadOnlyList<ScanEngineResult?> rawResults,
        long scannedBytes,
        TimeSpan totalDuration)
    {
        var completed = rawResults.Where(static r => r is not null).Select(static r => r!).ToList();
        if (completed.Count == 0)
        {
            return BuildCompositeErrorResult(
                ScanVerdict.Failed,
                ScanFailureCode.ScanError,
                scannedBytes,
                totalDuration,
                "No child scan engines produced a result.");
        }

        var overallVerdict = ScanVerdict.Clean;
        var findings = new List<ScanFinding>();
        var flattened = new List<ScanEngineResult>(completed.Count);
        var failureCode = ScanFailureCode.None;
        string? errorMessage = null;
        var versions = new StringBuilder();

        foreach (var child in completed)
        {
            overallVerdict = ScanVerdictPrecedence.Combine(overallVerdict, child.Verdict);
            findings.AddRange(child.Findings);
            flattened.AddRange(ScanVerdictPrecedence.FlattenResults(child));
            AppendEngineVersion(versions, child.EngineName, child.RulesOrDatabaseVersion);

            if (child.FailureCode != ScanFailureCode.None
                && (failureCode == ScanFailureCode.None
                    || ScanVerdictPrecedence.Rank(child.Verdict) >= ScanVerdictPrecedence.Rank(overallVerdict)))
            {
                failureCode = child.FailureCode;
                errorMessage ??= child.ErrorMessage;
            }
        }

        if (overallVerdict is ScanVerdict.Clean or ScanVerdict.Infected)
        {
            failureCode = ScanFailureCode.None;
            errorMessage = null;
        }

        return new ScanEngineResult(
            EngineName: EngineName,
            Verdict: overallVerdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "composite",
            RulesOrDatabaseVersion: versions.Length > 0 ? versions.ToString() : null,
            Findings: findings,
            FailureCode: failureCode,
            Duration: totalDuration,
            ErrorMessage: errorMessage,
            SubResults: flattened);
    }

    private ScanEngineResult BuildCompositeErrorResult(
        ScanVerdict verdict,
        ScanFailureCode failureCode,
        long scannedBytes,
        TimeSpan duration,
        string errorMessage) =>
        new(
            EngineName: EngineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "composite",
            RulesOrDatabaseVersion: null,
            Findings: [],
            FailureCode: failureCode,
            Duration: duration,
            ErrorMessage: errorMessage);

    private readonly record struct StagedPayload(
        byte[]? Buffer,
        int Length,
        SpooledPayloadLease? SpoolLease,
        ScanEngineResult? Failure)
    {
        public static StagedPayload FromMemory(
            byte[] buffer,
            int length) =>
            new(buffer, length, SpoolLease: null, Failure: null);

        public static StagedPayload FromSpool(SpooledPayloadLease lease) =>
            new(Buffer: null, Length: 0, lease, Failure: null);

        public static StagedPayload FromFailure(ScanEngineResult failure) =>
            new(Buffer: null, Length: 0, SpoolLease: null, failure);
    }

    private sealed class ConcatenatedReadStream(
        Stream first,
        Stream second) : Stream
    {
        private bool _firstExhausted;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            // Read-only stream.
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (!_firstExhausted)
            {
                var n = first.Read(buffer, offset, count);
                if (n > 0)
                {
                    return n;
                }

                _firstExhausted = true;
            }

            return second.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!_firstExhausted)
            {
                var n = await first.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (n > 0)
                {
                    return n;
                }

                _firstExhausted = true;
            }

            return await second.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();
    }
}
