using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Engine.Composite;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

#pragma warning disable SCS0018, SEC0112, SEC0116 // Unit tests manage isolated temp directories under Path.GetTempPath().

namespace AdaskoTheBeAsT.FileScan.Engines.Test;

public sealed class CompositeEngineCoverageTests : IDisposable
{
    private readonly string _tempRoot;

    public CompositeEngineCoverageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filescan-comp-cov-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CompositeScanEngine_CoversValidationSingleEngineHealthErrorsAndDiAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        ((Action)(() => _ = new CompositeScanEngine(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new CompositeScanEngine([]))).Should().Throw<ArgumentException>();

        var engine1 = CreateEngineMock("e1", maxBytes: 100, supportsLocal: true);
        var engine2 = CreateEngineMock(" ", maxBytes: 50, supportsLocal: false);

        var singleComposite = new CompositeScanEngine(
            [engine1.Object],
            options: Options.Create(
                new CompositeEngineOptions
                {
                    EngineName = " ",
                }));
        singleComposite.EngineName.Should().Be(CompositeEngineOptions.DefaultEngineName);
        singleComposite.ChildEngines.Should().ContainSingle();
        singleComposite.MaximumFileBytes.Should().Be(100);
        singleComposite.SupportsTrustedLocalFilePath.Should().BeTrue();

        // Single-engine ScanStreamAsync & ScanLocalFileAsync fast paths + declared length errors
        await using var empty = new MemoryStream();
        (await singleComposite.ScanStreamAsync(empty, -1, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);
        (await singleComposite.ScanStreamAsync(empty, 101, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadTooLarge);
        (await singleComposite.ScanLocalFileAsync("/tmp/f", -1, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);
        (await singleComposite.ScanLocalFileAsync("/tmp/f", 101, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadTooLarge);

        engine1.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateResult("e1", ScanVerdict.Clean, 4, rulesVersion: "v1"));
        engine1.Setup(e => e.ScanLocalFileAsync(
                "/tmp/f",
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateResult("e1", ScanVerdict.Clean, 4, rulesVersion: "v1"));
        (await singleComposite.ScanStreamAsync(empty, 4, cancellationToken: ct)).Verdict.Should().Be(ScanVerdict.Clean);
        (await singleComposite.ScanLocalFileAsync("/tmp/f", 4, cancellationToken: ct)).Verdict.Should()
            .Be(ScanVerdict.Clean);

        // Multi-engine CheckHealthAsync: healthy + thrown non-cancel exception + blank engine name
        engine1.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("e1", IsHealthy: true, RulesOrDatabaseVersion: "v1", Description: "ok"));
        engine2.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        var multi = new CompositeScanEngine([engine1.Object, engine2.Object]);
        var health = await multi.CheckHealthAsync(ct);
        health.IsHealthy.Should().BeFalse();
        health.RulesOrDatabaseVersion.Should().Be("e1:v1");
        health.Description.Should().Contain("down");

        // Health caller cancellation rethrows
        using (var cancelCts = new CancellationTokenSource())
        {
            await cancelCts.CancelAsync();
            engine1.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cancelCts.Token));
            Func<Task<ScanEngineHealth>> cancelHealthAct =
                async () => await singleComposite.CheckHealthAsync(cancelCts.Token);
            await cancelHealthAct.Should().ThrowAsync<OperationCanceledException>();
        }

        // CompositeEngineServiceCollectionExtensions: 0, 1, and 2 registrations + config overload
        var emptySvc = new ServiceCollection();
        emptySvc.AddFileScanCompositeEngine();
        await using (var sp0 = emptySvc.BuildServiceProvider())
        {
            ((Action)(() => _ = sp0.GetRequiredService<IScanEngine>())).Should().Throw<InvalidOperationException>();
        }

        var oneSvc = new ServiceCollection();
        oneSvc.AddSingleton(new ScanEngineRegistration("e1", _ => engine1.Object));
        oneSvc.AddFileScanCompositeEngine(o => o.EngineName = "comp-1");
        await using (var sp1 = oneSvc.BuildServiceProvider())
        {
            sp1.GetRequiredService<IScanEngine>().Should().BeSameAs(engine1.Object);
        }

        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScan:Engines:Composite:EngineName"] = "comp-cfg",
                })
            .Build();
        var twoSvc = new ServiceCollection();
        twoSvc.AddSingleton(new ScanEngineRegistration("e1", _ => engine1.Object));
        twoSvc.AddSingleton(new ScanEngineRegistration("e2", _ => engine2.Object));
        twoSvc.AddFileScanCompositeEngine(cfg);
        await using var sp2 = twoSvc.BuildServiceProvider();
        var resolvedComposite = sp2.GetRequiredService<IScanEngine>();
        resolvedComposite.Should().BeOfType<CompositeScanEngine>();
        resolvedComposite.EngineName.Should().Be("comp-cfg");
    }

    [Fact]
    public async Task CompositeScanEngine_CoversMemorySpillSpoolErrorsShortCircuitAndRandomAccessStreamAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var spoolDir = Path.Combine(_tempRoot, "spool");
        var spoolManager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = spoolDir,
                    SpoolBudgetBytes = 4096,
                    MaxConcurrentSpools = 4,
                }));

        var localEngine = CreateEngineMock("local", maxBytes: 100, supportsLocal: true);
        var streamEngine = CreateEngineMock("stream", maxBytes: 100, supportsLocal: false);

        var sut = new CompositeScanEngine(
            [localEngine.Object, streamEngine.Object],
            spoolManager,
            Options.Create(
                new CompositeEngineOptions
                {
                    InMemoryThresholdBytes = 8,
                    CancelOnFirstNonClean = true,
                }));

        // 1. Memory buffer length mismatch (declared 6, stream has 3)
        await using (var shortStream = new MemoryStream([1, 2, 3]))
        {
            var mismatch = await sut.ScanStreamAsync(shortStream, expectedLength: 6, cancellationToken: ct);
            mismatch.FailureCode.Should().Be(ScanFailureCode.LengthMismatch);
        }

        // 2. Memory buffer exceeds MaximumFileBytes while reading (unknown expectedLength)
        var tinyMaxEngine1 = CreateEngineMock("t1", maxBytes: 4, supportsLocal: false);
        var tinyMaxEngine2 = CreateEngineMock("t2", maxBytes: 4, supportsLocal: false);
        var tinyComposite = new CompositeScanEngine(
            [tinyMaxEngine1.Object, tinyMaxEngine2.Object],
            spoolManager,
            Options.Create(
                new CompositeEngineOptions
                {
                    InMemoryThresholdBytes = 10,
                }));
        await using (var tooBig = new MemoryStream(new byte[6]))
        {
            var res = await tinyComposite.ScanStreamAsync(tooBig, expectedLength: null, cancellationToken: ct);
            res.FailureCode.Should().Be(ScanFailureCode.PayloadTooLarge);
        }

        // 3. Spill from memory to spool via ConcatenatedReadStream (expectedLength == null, size > threshold=8)
        // AND exercise EVERY member of RandomAccessReadStream inside streamEngine callback!
        var payload20 = Encoding.UTF8.GetBytes("0123456789abcdefghij");
        localEngine.Setup(e => e.ScanLocalFileAsync(
                It.IsAny<string>(),
                20,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateResult("local", ScanVerdict.Clean, 20, rulesVersion: "1"));
        streamEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                20,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream view,
                long? _,
                ScanEngineOptions? _,
                CancellationToken token) => ExerciseRandomAccessStreamAsync(view, payload20, token));

        await using (var spillStream = new MemoryStream(payload20))
        {
            var spilled = await sut.ScanStreamAsync(spillStream, expectedLength: null, cancellationToken: ct);
            spilled.Verdict.Should().Be(ScanVerdict.Clean);
            spilled.ScannedBytes.Should().Be(20);
        }

        // 4. Direct spool errors: PayloadTooLarge & InvalidDataException (length mismatch) when expectedLength > threshold
        await using (var underStream = new MemoryStream(new byte[10]))
        {
            var directMismatch = await sut.ScanStreamAsync(underStream, expectedLength: 20, cancellationToken: ct);
            directMismatch.FailureCode.Should().Be(ScanFailureCode.LengthMismatch);
        }

        await using (var overStream = new MemoryStream(new byte[120]))
        {
            var spillTooLarge = await sut.ScanStreamAsync(overStream, expectedLength: null, cancellationToken: ct);
            spillTooLarge.FailureCode.Should().Be(ScanFailureCode.PayloadTooLarge);
        }

        // 5. All-local-path ScanLocalFileAsync (skips opening shared handle)
        var secondLocal = CreateEngineMock("local2", maxBytes: 100, supportsLocal: true);
        secondLocal.Setup(e => e.ScanLocalFileAsync(
                It.IsAny<string>(),
                20,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateResult("local2", ScanVerdict.Clean, 20));
        var sampleFile = Path.Combine(_tempRoot, "sample.bin");
        await File.WriteAllBytesAsync(sampleFile, payload20, ct);
        var allLocal = new CompositeScanEngine([localEngine.Object, secondLocal.Object]);
        (await allLocal.ScanLocalFileAsync(sampleFile, 20, cancellationToken: ct)).Verdict.Should()
            .Be(ScanVerdict.Clean);

        // 6. Mixed ScanLocalFileAsync error paths: missing file, missing directory, non-qualified path
        (await sut.ScanLocalFileAsync(Path.Combine(_tempRoot, "no-file.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);
        (await sut.ScanLocalFileAsync(Path.Combine(_tempRoot, "no-dir", "no-file.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);
        var relAct = () => sut.ScanLocalFileAsync("relative.bin", 4, cancellationToken: ct);
        await relAct.Should().ThrowAsync<ArgumentException>();

        // 7. Short-circuit CancelOnFirstNonClean + child generic exception + child FileScanStagingBusyException
        var failEngine = CreateEngineMock("fail", maxBytes: 100, supportsLocal: false);
        var slowEngine = CreateEngineMock("slow", maxBytes: 100, supportsLocal: false);
        failEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                CreateResult(
                    "fail",
                    ScanVerdict.Failed,
                    4,
                    failureCode: ScanFailureCode.EngineUnavailable,
                    errorMessage: "offline"));
        slowEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream _,
                long? _,
                ScanEngineOptions? _,
                CancellationToken token) => DelayEngineResultAsync(token));

        var shortCircuit = new CompositeScanEngine(
            [failEngine.Object, slowEngine.Object],
            spoolManager,
            Options.Create(
                new CompositeEngineOptions
                {
                    CancelOnFirstNonClean = true,
                }));
        await using (var s4 = new MemoryStream([1, 2, 3, 4]))
        {
            var res = await shortCircuit.ScanStreamAsync(s4, 4, cancellationToken: ct);
            res.Verdict.Should().Be(ScanVerdict.Failed);
            res.FailureCode.Should().Be(ScanFailureCode.EngineUnavailable);
            res.ErrorMessage.Should().Be("offline");
        }

        // Generic child exception becomes ScanError, while FileScanStagingBusyException rethrows
        failEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("crash"));
        slowEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateResult("slow", ScanVerdict.Clean, 4));
        await using (var s4b = new MemoryStream([1, 2, 3, 4]))
        {
            var res = await shortCircuit.ScanStreamAsync(s4b, 4, cancellationToken: ct);
            res.Verdict.Should().Be(ScanVerdict.Failed);
            res.FailureCode.Should().Be(ScanFailureCode.ScanError);
        }

        failEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileScanStagingBusyException(10, 0, 1, 1));
        await using (var s4c = new MemoryStream([1, 2, 3, 4]))
        {
            Func<Task<ScanEngineResult>> busyAct = async () =>
                await shortCircuit.ScanStreamAsync(s4c, 4, cancellationToken: ct);
            await busyAct.Should().ThrowAsync<FileScanStagingBusyException>();
        }

        // 8. Exercise ConcatenatedReadStream and AggregateResults empty-child fallback
        await ExerciseConcatenatedReadStreamAndEmptyAggregateAsync(shortCircuit, ct);
    }

    private static async Task ExerciseConcatenatedReadStreamAndEmptyAggregateAsync(
        CompositeScanEngine composite,
        CancellationToken ct)
    {
        var concatType = typeof(CompositeScanEngine).GetNestedType("ConcatenatedReadStream", BindingFlags.NonPublic);
        concatType.Should().NotBeNull();

        ExerciseConcatenatedReadStreamSync(concatType);

        await using (var first2 = new MemoryStream([7, 8]))
        await using (var second2 = new MemoryStream([9, 10]))
        await using (var concat2 = (Stream)Activator.CreateInstance(concatType, first2, second2)!)
        {
            var asyncBuf = new byte[4];
#pragma warning disable CA1835 // Deliberately testing the byte[] ReadAsync override on ConcatenatedReadStream.
            (await concat2.ReadAsync(asyncBuf, 0, 2, ct)).Should().Be(2);
            (await concat2.ReadAsync(asyncBuf, 2, 2, ct)).Should().Be(2);
            (await concat2.ReadAsync(asyncBuf, 0, 1, ct)).Should().Be(0);
#pragma warning restore CA1835
            asyncBuf.Should().Equal(7, 8, 9, 10);
        }

        var aggregateMethod = typeof(CompositeScanEngine).GetMethod(
            "AggregateResults",
            BindingFlags.Instance | BindingFlags.NonPublic);
        aggregateMethod.Should().NotBeNull();
        var emptyAgg = (ScanEngineResult)aggregateMethod.Invoke(
            composite,
            [
                new ScanEngineResult?[]
                {
                    null,
                    null,
                },
                0L, TimeSpan.FromMilliseconds(1),
            ])!;
        emptyAgg.Verdict.Should().Be(ScanVerdict.Failed);
        emptyAgg.FailureCode.Should().Be(ScanFailureCode.ScanError);
    }

    private static void ExerciseConcatenatedReadStreamSync(Type concatType)
    {
        using var first = new MemoryStream([1, 2, 3]);
        using var second = new MemoryStream([4, 5, 6]);
        using var concat = (Stream)Activator.CreateInstance(concatType, first, second)!;

        concat.CanRead.Should().BeTrue();
        concat.CanSeek.Should().BeFalse();
        concat.CanWrite.Should().BeFalse();
        ((Action)(() => _ = concat.Length)).Should().Throw<NotSupportedException>();
        ((Action)(() => _ = concat.Position)).Should().Throw<NotSupportedException>();
        ((Action)(() => concat.Position = 0)).Should().Throw<NotSupportedException>();
        ((Action)(() => concat.Seek(0, SeekOrigin.Begin))).Should().Throw<NotSupportedException>();
        ((Action)(() => concat.SetLength(1))).Should().Throw<NotSupportedException>();
        ((Action)(() => concat.Write([1], 0, 1))).Should().Throw<NotSupportedException>();
        concat.Flush();

        var buf = new byte[6];
        concat.Read(buf, 0, 3).Should().Be(3);
        concat.Read(buf, 3, 3).Should().Be(3);
        concat.Read(buf, 0, 1).Should().Be(0);
        buf.Should().Equal(1, 2, 3, 4, 5, 6);
    }

    private static async Task<ScanEngineResult> ExerciseRandomAccessStreamAsync(
        Stream view,
        byte[] expectedBytes,
        CancellationToken token)
    {
        ExerciseRandomAccessStreamSync(view, expectedBytes);

        var asyncBuf = new byte[expectedBytes.Length];
        (await view.ReadAsync(Memory<byte>.Empty, token)).Should().Be(0);
#pragma warning disable CA1835 // Deliberately testing the byte[] ReadAsync override on RandomAccessReadStream.
        (await view.ReadAsync(asyncBuf, 0, 10, token)).Should().Be(10);
#pragma warning restore CA1835
        (await view.ReadAsync(asyncBuf.AsMemory(10, 10), token)).Should().Be(10);
        (await view.ReadAsync(asyncBuf.AsMemory(0, 1), token)).Should().Be(0);
        asyncBuf.Should().Equal(expectedBytes);

        return CreateResult("stream", ScanVerdict.Clean, expectedBytes.Length, rulesVersion: "2");
    }

    private static void ExerciseRandomAccessStreamSync(
        Stream view,
        byte[] expectedBytes)
    {
        view.CanRead.Should().BeTrue();
        view.CanSeek.Should().BeTrue();
        view.CanWrite.Should().BeFalse();
        view.Length.Should().Be(expectedBytes.Length);
        view.Flush();

        ((Action)(() => view.Position = -1)).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => view.Position = expectedBytes.Length + 1)).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => view.SetLength(1))).Should().Throw<NotSupportedException>();
        ((Action)(() => view.Write([1], 0, 1))).Should().Throw<NotSupportedException>();
        ((Action)(() => view.Seek(0, (SeekOrigin)99))).Should().Throw<ArgumentOutOfRangeException>();

        view.Seek(5, SeekOrigin.Begin).Should().Be(5);
        view.Seek(2, SeekOrigin.Current).Should().Be(7);
        view.Seek(-3, SeekOrigin.End).Should().Be(expectedBytes.Length - 3);
        view.Position = 0;

        var buf = new byte[expectedBytes.Length];
        view.Read(Span<byte>.Empty).Should().Be(0);
        view.Read(buf, 0, 10).Should().Be(10);
        view.Read(buf.AsSpan(10, 10)).Should().Be(10);
        view.Read(buf, 0, 1).Should().Be(0);
        buf.Should().Equal(expectedBytes);
        view.Position = 0;
    }

    private static async Task<ScanEngineResult> DelayEngineResultAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), token);
        return CreateResult("slow", ScanVerdict.Clean, 4);
    }

    private static Mock<IScanEngine> CreateEngineMock(
        string name,
        long maxBytes,
        bool supportsLocal)
    {
        var mock = new Mock<IScanEngine>(MockBehavior.Strict);
        mock.SetupGet(e => e.EngineName).Returns(name);
        mock.SetupGet(e => e.MaximumFileBytes).Returns(maxBytes);
        mock.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(supportsLocal);
        return mock;
    }

    private static ScanEngineResult CreateResult(
        string engineName,
        ScanVerdict verdict,
        long scannedBytes,
        string? rulesVersion = null,
        ScanFailureCode failureCode = ScanFailureCode.None,
        string? errorMessage = null) =>
        new(
            EngineName: engineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: rulesVersion,
            Findings: [],
            FailureCode: failureCode,
            ErrorMessage: errorMessage);
}
