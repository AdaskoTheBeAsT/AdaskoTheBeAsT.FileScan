using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.FileSystem;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

#pragma warning disable SCS0018, SEC0112, SEC0116 // Unit tests manage isolated temp directories under Path.GetTempPath().

namespace AdaskoTheBeAsT.FileScan.Core.Test;

public sealed class CorePlatformTests : IDisposable
{
    private readonly string _tempRoot;

    public CorePlatformTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filescan-core-test-{Guid.NewGuid():N}");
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
    public void ContractsJsonContext_RoundTripsAllDtosAndVersionSummary()
    {
        var job = new ScanJob
        {
            JobId = "job-1",
            CorrelationId = "corr-1",
            StoreName = "s3-in",
            ObjectKey = "uploads/file.pdf",
            ExpectedVersion = "v1",
            ExpectedLength = 1024,
            ReplySinkName = "verdicts",
            Options = new ScanEngineOptions
            {
                TimeoutSeconds = 30,
                IncludeTags = true,
                IncludeMetadata = true,
                IncludePatterns = false,
                FastScan = true,
                MaxMatchesPerPattern = 5,
                EngineParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["mode"] = "strict",
                },
            },
        };

        var jobBytes = ScanJobSerializer.SerializeJob(job);
        var parsedJob = ScanJobSerializer.TryDeserializeJob(jobBytes, out var deserialized, out var error);
        parsedJob.Should().BeTrue();
        error.Should().BeNull();
        deserialized.Should().NotBeNull();
        deserialized.JobId.Should().Be("job-1");
        deserialized.Options!.EngineParameters!["mode"].Should().Be("strict");

        var result = new ScanJobResult
        {
            JobId = "job-1",
            CorrelationId = "corr-1",
            StoreName = "s3-in",
            ObjectKey = "uploads/file.pdf",
            ScannedVersion = "v1",
            ScannedBytes = 1024,
            Verdict = ScanVerdict.Infected,
            FailureCode = ScanFailureCode.None,
            Engines =
            [
                new ScanEngineResult(
                    "yarax",
                    ScanVerdict.Infected,
                    1024,
                    "1.1.0",
                    "42",
                    [
                        new ScanFinding(
                            "yarax",
                            "EICAR_Rule",
                            "default",
                            ["eicar"],
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["sev"] = "high",
                            }),
                    ],
                    Duration: TimeSpan.FromMilliseconds(12)),
                new ScanEngineResult(
                    "clamav",
                    ScanVerdict.Infected,
                    1024,
                    "1.4.2",
                    "27841",
                    [new ScanFinding("clamav", "Win.Test.EICAR_HDB-1")],
                    Duration: TimeSpan.FromMilliseconds(8)),
            ],
            CompletedAtUtc = new DateTimeOffset(2026, 4, 18, 12, 0, 0, TimeSpan.Zero),
        };

        result.GetEngineVersionsSummary().Should().Be("yarax:42,clamav:27841");

        var resJson = JsonSerializer.Serialize(result, FileScanJsonSerializerContext.Default.ScanJobResult);
        var resBack = JsonSerializer.Deserialize(resJson, FileScanJsonSerializerContext.Default.ScanJobResult);
        resBack.Should().NotBeNull();
        resBack.Verdict.Should().Be(ScanVerdict.Infected);
        resBack.Engines.Should().HaveCount(2);
        resBack.Engines[0]
            .Findings.Should()
            .ContainSingle(f => string.Equals(f.Identifier, "EICAR_Rule", StringComparison.Ordinal));
        resBack.Engines[1]
            .Findings.Should()
            .ContainSingle(f => string.Equals(f.Identifier, "Win.Test.EICAR_HDB-1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ScanVerdict.Clean, ScanVerdict.Clean, ScanVerdict.Clean)]
    [InlineData(ScanVerdict.Clean, ScanVerdict.Failed, ScanVerdict.Failed)]
    [InlineData(ScanVerdict.Clean, ScanVerdict.Incomplete, ScanVerdict.Incomplete)]
    [InlineData(ScanVerdict.Failed, ScanVerdict.Incomplete, ScanVerdict.Incomplete)]
    [InlineData(ScanVerdict.Clean, ScanVerdict.Infected, ScanVerdict.Infected)]
    [InlineData(ScanVerdict.Failed, ScanVerdict.Infected, ScanVerdict.Infected)]
    [InlineData(ScanVerdict.Incomplete, ScanVerdict.Infected, ScanVerdict.Infected)]
    public void ScanVerdictPrecedence_EnforcesFailClosedPrecedenceOrder(
        ScanVerdict first,
        ScanVerdict second,
        ScanVerdict expected)
    {
        ScanVerdictPrecedence.Combine(first, second).Should().Be(expected);
        ScanVerdictPrecedence.Combine(second, first).Should().Be(expected);
    }

    [Fact]
    public void ScanVerdictPrecedence_FlattensCompositeSubResults()
    {
        var child1 = new ScanEngineResult("yarax", ScanVerdict.Clean, 5, "1", "10", []);
        var child2 = new ScanEngineResult(
            "clamav",
            ScanVerdict.Infected,
            5,
            "1",
            "20",
            [new ScanFinding("clamav", "Test.Sig")]);
        var composite = new ScanEngineResult(
            "composite",
            ScanVerdict.Infected,
            5,
            "composite",
            RulesOrDatabaseVersion: null,
            child2.Findings,
            SubResults: [child1, child2]);

        var flattened = ScanVerdictPrecedence.FlattenResults(composite);
        flattened.Should().HaveCount(2);
        flattened[0].EngineName.Should().Be("yarax");
        flattened[1].EngineName.Should().Be("clamav");
    }

    [Fact]
    public async Task FileScanSpoolManager_EnforcesBudgetConcurrencyAndDeletesTempFileOnDisposeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = _tempRoot,
                    SpoolBudgetBytes = 64,
                    MaxConcurrentSpools = 1,
                }));

        // Seed an abandoned spool file and confirm startup cleanup removes it.
        var abandoned = Path.Combine(_tempRoot, "filescan-spool-abandoned.tmp");
        await File.WriteAllBytesAsync(abandoned, [1, 2, 3], ct);
        manager.CleanupAbandonedSpoolFiles().Should().Be(1);
        File.Exists(abandoned).Should().BeFalse();

        string spoolPath;
        await using (var src = new MemoryStream(new byte[32]))
        using (var lease = await manager.SpoolAsync(
                   src,
                   expectedLength: 32,
                   maximumFileBytes: 1024,
                   cancellationToken: ct))
        {
            spoolPath = lease.FilePath;
            File.Exists(spoolPath).Should().BeTrue();
            manager.ActiveSpools.Should().Be(1);
            manager.AvailableSpoolBytes.Should().Be(32);
            manager.HasCapacity(1).Should().BeFalse();

            // Second concurrent spool should reject with FileScanStagingBusyException.
            await using var secondSrc = new MemoryStream(new byte[4]);
            Func<Task> actBusy = async () => _ = await manager.SpoolAsync(
                secondSrc,
                expectedLength: 4,
                maximumFileBytes: 1024,
                cancellationToken: ct);
            await actBusy.Should().ThrowAsync<FileScanStagingBusyException>();
        }

        File.Exists(spoolPath).Should().BeFalse();
        manager.ActiveSpools.Should().Be(0);
        manager.AvailableSpoolBytes.Should().Be(64);
    }

    [Fact]
    public async Task ScanJobProcessor_ProcessesCleanAndInfectedJobsAndRunsPostScanActionAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Encoding.UTF8.GetBytes("hello-filescan-worker");
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "doc.txt"), payload, ct);

        var store = new StoragePayloadStoreAdapter(
            new FileSystemStorage(
                new FileSystemStorageOptions
                {
                    StoreName = "local",
                    RootDirectory = _tempRoot,
                    AllowDirectLocalPath = false,
                }));

        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1024 * 1024);
        engineMock
            .Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                payload.LongLength,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ScanEngineResult(
                    "yarax",
                    ScanVerdict.Clean,
                    payload.LongLength,
                    "1.1.0",
                    "7",
                    []));

        var refScanner = new ReferenceScannerService(new PayloadStoreResolver([store]), engineMock.Object);

        ScanJobResult? publishedResult = null;
        VerdictPublishContext? publishedCtx = null;
        var sinkMock = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkMock.SetupGet(s => s.SinkName).Returns("default-sink");
        sinkMock
            .Setup(s => s.PublishAsync(
                It.IsAny<ScanJobResult>(),
                It.IsAny<VerdictPublishContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<ScanJobResult, VerdictPublishContext?, CancellationToken>((
                r,
                c,
                _) =>
            {
                publishedResult = r;
                publishedCtx = c;
            })
            .Returns(Task.CompletedTask);

        var postActionMock = new Mock<IPostScanAction>(MockBehavior.Strict);
        postActionMock.SetupGet(a => a.ActionName).Returns("tagger");
        postActionMock.Setup(a => a.CanHandle("local")).Returns(value: true);
        postActionMock
            .Setup(a => a.ExecuteAsync(It.IsAny<ScanJob>(), It.IsAny<ScanJobResult>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var processor = new ScanJobProcessor(
            refScanner,
            new VerdictSinkResolver(
                [sinkMock.Object],
                Options.Create(
                    new WorkerPipelineOptions
                    {
                        DefaultVerdictSinkName = "default-sink",
                    })),
            engineMock.Object,
            postScanActions: [postActionMock.Object]);

        var leaseMock = new Mock<IScanJobLease>(MockBehavior.Strict);
        leaseMock.SetupGet(l => l.Job)
            .Returns(
                new ScanJob
                {
                    JobId = "job-100",
                    CorrelationId = "corr-100",
                    StoreName = "local",
                    ObjectKey = "doc.txt",
                });
        leaseMock.SetupGet(l => l.DeliveryId).Returns("del-100");
        leaseMock.SetupGet(l => l.DeliveryCount).Returns(1);
        leaseMock.SetupGet(l => l.RecommendedRenewInterval).Returns((TimeSpan?)null);
        leaseMock.SetupGet(l => l.TraceParent).Returns("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        leaseMock.SetupGet(l => l.TraceState).Returns("vendor=1");
        leaseMock.SetupGet(l => l.ParseFailureReason).Returns((string?)null);
        leaseMock.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        leaseMock.Setup(l => l.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var outcome = await processor.ProcessAsync(leaseMock.Object, ct);

        outcome.Should().Be(JobProcessingOutcome.CompletedClean);
        publishedResult.Should().NotBeNull();
        publishedResult.Verdict.Should().Be(ScanVerdict.Clean);
        publishedResult.ScannedBytes.Should().Be(payload.LongLength);
        publishedResult.Engines.Should()
            .ContainSingle(e => string.Equals(e.EngineName, "yarax", StringComparison.Ordinal)
                                && string.Equals(e.RulesOrDatabaseVersion, "7", StringComparison.Ordinal));
        publishedCtx.Should().NotBeNull();
        publishedCtx.TraceParent.Should().NotBeNullOrWhiteSpace();
        postActionMock.Verify(
            a => a.ExecuteAsync(It.IsAny<ScanJob>(), It.IsAny<ScanJobResult>(), It.IsAny<CancellationToken>()),
            Times.Once);
        leaseMock.Verify(l => l.CompleteAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScanJobProcessor_DeadLettersInvalidJobAndPublishesFailedVerdictOnMissingObjectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new StoragePayloadStoreAdapter(
            new FileSystemStorage(
                new FileSystemStorageOptions
                {
                    StoreName = "local",
                    RootDirectory = _tempRoot,
                }));
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1024);

        ScanJobResult? published = null;
        var sinkMock = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkMock.SetupGet(s => s.SinkName).Returns("default");
        sinkMock
            .Setup(s => s.PublishAsync(
                It.IsAny<ScanJobResult>(),
                It.IsAny<VerdictPublishContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<ScanJobResult, VerdictPublishContext?, CancellationToken>((
                r,
                _,
                _) => published = r)
            .Returns(Task.CompletedTask);

        var processor = new ScanJobProcessor(
            new ReferenceScannerService(new PayloadStoreResolver([store]), engineMock.Object),
            new VerdictSinkResolver(
                [sinkMock.Object],
                Options.Create(
                    new WorkerPipelineOptions
                    {
                        DefaultVerdictSinkName = "default",
                    })),
            engineMock.Object);

        // 1) Null job -> DeadLettered
        var badLease = new Mock<IScanJobLease>(MockBehavior.Strict);
        badLease.SetupGet(l => l.Job).Returns((ScanJob?)null);
        badLease.SetupGet(l => l.DeliveryId).Returns("del-bad");
        badLease.SetupGet(l => l.TraceParent).Returns((string?)null);
        badLease.SetupGet(l => l.TraceState).Returns((string?)null);
        badLease.SetupGet(l => l.ParseFailureReason).Returns("Corrupt JSON");
        badLease.Setup(l => l.DeadLetterAsync(
                nameof(ScanFailureCode.InvalidJob),
                "Corrupt JSON",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        (await processor.ProcessAsync(badLease.Object, ct)).Should().Be(JobProcessingOutcome.DeadLettered);

        // 2) Missing payload object -> permanent Failed verdict published & CompletedFailed
        var missingLease = new Mock<IScanJobLease>(MockBehavior.Strict);
        missingLease.SetupGet(l => l.Job)
            .Returns(
                new ScanJob
                {
                    JobId = "job-missing",
                    StoreName = "local",
                    ObjectKey = "does-not-exist.bin",
                });
        missingLease.SetupGet(l => l.DeliveryId).Returns("del-missing");
        missingLease.SetupGet(l => l.DeliveryCount).Returns(1);
        missingLease.SetupGet(l => l.RecommendedRenewInterval).Returns((TimeSpan?)null);
        missingLease.SetupGet(l => l.TraceParent).Returns((string?)null);
        missingLease.SetupGet(l => l.TraceState).Returns((string?)null);
        missingLease.SetupGet(l => l.ParseFailureReason).Returns((string?)null);
        missingLease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        (await processor.ProcessAsync(missingLease.Object, ct)).Should().Be(JobProcessingOutcome.CompletedFailed);
        published.Should().NotBeNull();
        published.Verdict.Should().Be(ScanVerdict.Failed);
        published.FailureCode.Should().Be(ScanFailureCode.PayloadNotFound);
    }
}
