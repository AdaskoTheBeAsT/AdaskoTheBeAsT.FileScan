using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Core.Test;

public sealed class ProcessorAndAdaptersCoverageTests
{
    [Theory]
    [InlineData(
        typeof(FileScanPayloadTooLargeException),
        ScanVerdict.Incomplete,
        ScanFailureCode.PayloadTooLarge,
        JobProcessingOutcome.CompletedIncomplete)]
    [InlineData(
        typeof(InvalidDataException),
        ScanVerdict.Incomplete,
        ScanFailureCode.LengthMismatch,
        JobProcessingOutcome.CompletedIncomplete)]
    [InlineData(
        typeof(FileScanStoreNotFoundException),
        ScanVerdict.Failed,
        ScanFailureCode.StoreNotFound,
        JobProcessingOutcome.CompletedFailed)]
    [InlineData(
        typeof(FileScanInvalidObjectKeyException),
        ScanVerdict.Failed,
        ScanFailureCode.InvalidObjectKey,
        JobProcessingOutcome.CompletedFailed)]
    [InlineData(
        typeof(FileScanPayloadNotFoundException),
        ScanVerdict.Failed,
        ScanFailureCode.PayloadNotFound,
        JobProcessingOutcome.CompletedFailed)]
    [InlineData(
        typeof(FileScanPayloadVersionMismatchException),
        ScanVerdict.Failed,
        ScanFailureCode.VersionMismatch,
        JobProcessingOutcome.CompletedFailed)]
    [InlineData(
        typeof(ArgumentOutOfRangeException),
        ScanVerdict.Failed,
        ScanFailureCode.InvalidScanOptions,
        JobProcessingOutcome.CompletedFailed)]
    public async Task ScanJobProcessor_ClassifiesAllTerminalExceptionsAndPublishesVerdictAsync(
        Type exceptionType,
        ScanVerdict expectedVerdict,
        ScanFailureCode expectedCode,
        JobProcessingOutcome expectedOutcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var ex = (Exception)Activator.CreateInstance(exceptionType)!;
        var scanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        scanner.Setup(s => s.ScanReferenceAsync(It.IsAny<ScanReferenceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        ScanJobResult? published = null;
        var sink = CreateMockSink("verdicts", r => published = r);
        var spoolMonitor = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMonitor.Setup(m => m.HasCapacity(It.IsAny<long>())).Returns(value: true);
        var processor = CreateProcessor(scanner.Object, sink.Object, spoolMonitor: spoolMonitor.Object);
        var lease = CreateMockLease(CreateJob());
        lease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var outcome = await processor.ProcessAsync(lease.Object, ct);

        outcome.Should().Be(expectedOutcome);
        published.Should().NotBeNull();
        published.Verdict.Should().Be(expectedVerdict);
        published.FailureCode.Should().Be(expectedCode);
        lease.Verify(l => l.CompleteAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScanJobProcessor_CoversDeadLetterInvalidJobAndMissingSinkAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var scanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        var sink = CreateMockSink("verdicts");
        var processor = CreateProcessor(scanner.Object, sink.Object);

        var nullJobLease = new Mock<IScanJobLease>(MockBehavior.Strict);
        nullJobLease.SetupGet(l => l.DeliveryId).Returns("d-1");
        nullJobLease.SetupGet(l => l.TraceParent).Returns((string?)null);
        nullJobLease.SetupGet(l => l.TraceState).Returns((string?)null);
        nullJobLease.SetupGet(l => l.Job).Returns((ScanJob?)null);
        nullJobLease.SetupGet(l => l.ParseFailureReason).Returns("bad json");
        nullJobLease.Setup(l => l.DeadLetterAsync(
                nameof(ScanFailureCode.InvalidJob),
                "bad json",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        (await processor.ProcessAsync(nullJobLease.Object, ct)).Should().Be(JobProcessingOutcome.DeadLettered);
        nullJobLease.VerifyAll();

        var blankJobLease = CreateMockLease(CreateJob(jobId: " "));
        blankJobLease.SetupGet(l => l.ParseFailureReason).Returns((string?)null);
        blankJobLease.Setup(l => l.DeadLetterAsync(
                nameof(ScanFailureCode.InvalidJob),
                It.Is<string>(s => s.Contains("JobId", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await processor.ProcessAsync(blankJobLease.Object, ct)).Should().Be(JobProcessingOutcome.DeadLettered);
        blankJobLease.Verify(
            l => l.DeadLetterAsync(
                nameof(ScanFailureCode.InvalidJob),
                It.Is<string>(s => s.Contains("JobId", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()),
            Times.Once);

        var missingSinkLease = CreateMockLease(CreateJob(replySink: "no-such-sink"));
        missingSinkLease.Setup(l => l.DeadLetterAsync(
                nameof(ScanFailureCode.ReplySinkNotFound),
                It.Is<string>(s => s.Contains("no-such-sink", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await processor.ProcessAsync(missingSinkLease.Object, ct)).Should().Be(JobProcessingOutcome.DeadLettered);
        missingSinkLease.Verify(
            l => l.DeadLetterAsync(
                nameof(ScanFailureCode.ReplySinkNotFound),
                It.Is<string>(s => s.Contains("no-such-sink", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task
        ScanJobProcessor_CoversTransientRetriesBackoffDeadLetterPostScanActionsLockRenewalAndTimeoutsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var sink = CreateMockSink("verdicts");

        var transientScanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        transientScanner.Setup(s => s.ScanReferenceAsync(
                It.IsAny<ScanReferenceRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ReferenceScanResult
                {
                    StoreName = "store-a",
                    ObjectKey = "file.bin",
                    Verdict = ScanVerdict.Failed,
                    FailureCode = ScanFailureCode.EngineUnavailable,
                });

        var zeroDelayOptions = Options.Create(
            new WorkerPipelineOptions
            {
                MaxDeliveryCount = 5,
                BaseAbandonDelay = TimeSpan.Zero,
                MaxAbandonDelay = TimeSpan.FromSeconds(1),
                DefaultLockRenewInterval = TimeSpan.Zero,
            });
        var zeroDelayProcessor = CreateProcessor(transientScanner.Object, sink.Object, options: zeroDelayOptions);
        var zeroDelayLease = CreateMockLease(CreateJob(), deliveryCount: 1);
        zeroDelayLease.Setup(l => l.AbandonAsync(
                TimeSpan.Zero,
                nameof(ScanFailureCode.EngineUnavailable),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await zeroDelayProcessor.ProcessAsync(zeroDelayLease.Object, ct)).Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);

        var clampedDelayOptions = Options.Create(
            new WorkerPipelineOptions
            {
                MaxDeliveryCount = 5,
                BaseAbandonDelay = TimeSpan.FromMilliseconds(20),
                MaxAbandonDelay = TimeSpan.FromMilliseconds(5),
                DefaultLockRenewInterval = TimeSpan.Zero,
            });
        var clampedProcessor = CreateProcessor(transientScanner.Object, sink.Object, options: clampedDelayOptions);
        var clampedLease = CreateMockLease(CreateJob(), deliveryCount: 3);
        clampedLease.Setup(l => l.AbandonAsync(
                TimeSpan.FromMilliseconds(20),
                nameof(ScanFailureCode.EngineUnavailable),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await clampedProcessor.ProcessAsync(clampedLease.Object, ct)).Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);

        var options = Options.Create(
            new WorkerPipelineOptions
            {
                MaxDeliveryCount = 2,
                BaseAbandonDelay = TimeSpan.FromMilliseconds(10),
                MaxAbandonDelay = TimeSpan.FromMilliseconds(50),
                DefaultLockRenewInterval = TimeSpan.Zero,
            });

        var processor = CreateProcessor(transientScanner.Object, sink.Object, options: options);
        var lease1 = CreateMockLease(CreateJob(), deliveryCount: 1);
        lease1.Setup(l => l.AbandonAsync(
                TimeSpan.FromMilliseconds(10),
                nameof(ScanFailureCode.EngineUnavailable),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await processor.ProcessAsync(lease1.Object, ct)).Should().Be(JobProcessingOutcome.AbandonedForRetry);

        var lease2 = CreateMockLease(CreateJob(), deliveryCount: 2);
        lease2.Setup(l => l.DeadLetterAsync(
                nameof(ScanFailureCode.EngineUnavailable),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await processor.ProcessAsync(lease2.Object, ct)).Should().Be(JobProcessingOutcome.DeadLettered);

        var spoolMonitor = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMonitor.Setup(m => m.HasCapacity(It.IsAny<long>())).Returns(value: false);
        spoolMonitor.SetupGet(m => m.AvailableSpoolBytes).Returns(0);
        spoolMonitor.SetupGet(m => m.ActiveSpools).Returns(1);
        spoolMonitor.SetupGet(m => m.MaxConcurrentSpools).Returns(1);
        var busyProcessor = CreateProcessor(
            transientScanner.Object,
            sink.Object,
            options: options,
            spoolMonitor: spoolMonitor.Object);
        var leaseBusy = CreateMockLease(CreateJob(expectedLength: 500), deliveryCount: 1);
        leaseBusy.Setup(l => l.AbandonAsync(
                It.IsAny<TimeSpan?>(),
                nameof(FileScanStagingBusyException),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await busyProcessor.ProcessAsync(leaseBusy.Object, ct)).Should().Be(JobProcessingOutcome.AbandonedForRetry);

        var httpErrScanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        httpErrScanner.Setup(s => s.ScanReferenceAsync(It.IsAny<ScanReferenceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("net"));
        var httpLease = CreateMockLease(CreateJob());
        httpLease.Setup(l => l.AbandonAsync(
                It.IsAny<TimeSpan?>(),
                nameof(HttpRequestException),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await CreateProcessor(httpErrScanner.Object, sink.Object, options: options).ProcessAsync(httpLease.Object, ct))
            .Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);

        var genericErrScanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        genericErrScanner.Setup(s => s.ScanReferenceAsync(
                It.IsAny<ScanReferenceRequest>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("unexpected"));
        var genericLease = CreateMockLease(CreateJob());
        genericLease.Setup(l => l.AbandonAsync(
                It.IsAny<TimeSpan?>(),
                nameof(InvalidOperationException),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await CreateProcessor(genericErrScanner.Object, sink.Object, options: options)
                .ProcessAsync(genericLease.Object, ct))
            .Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);

        var slowScanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        slowScanner.Setup(s => s.ScanReferenceAsync(It.IsAny<ScanReferenceRequest>(), It.IsAny<CancellationToken>()))
            .Returns((
                ScanReferenceRequest _,
                CancellationToken token) => DelayScanAsync(token));

        ScanJobResult? timeoutVerdict = null;
        var timeoutSink = CreateMockSink("verdicts", r => timeoutVerdict = r);
        var timeoutProcessor = CreateProcessor(
            slowScanner.Object,
            timeoutSink.Object,
            options: Options.Create(
                new WorkerPipelineOptions
                {
                    MaxProcessingDuration = TimeSpan.FromMilliseconds(45),
                    DefaultLockRenewInterval = TimeSpan.FromMilliseconds(10),
                }));
        var renewingLease = CreateMockLease(CreateJob());
        renewingLease.Setup(l => l.RenewLockAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient renew failure"));
        renewingLease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        (await timeoutProcessor.ProcessAsync(renewingLease.Object, ct)).Should()
            .Be(JobProcessingOutcome.CompletedIncomplete);
        timeoutVerdict!.FailureCode.Should().Be(ScanFailureCode.ScanTimeout);

        using (var hostCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25)))
        {
            var cancelLease = CreateMockLease(CreateJob());
            var cancelProcessor = CreateProcessor(
                slowScanner.Object,
                sink.Object,
                options: Options.Create(
                    new WorkerPipelineOptions
                    {
                        DefaultLockRenewInterval = TimeSpan.Zero,
                    }));
            Func<Task<JobProcessingOutcome>> cancelAct = async () =>
                await cancelProcessor.ProcessAsync(cancelLease.Object, hostCts.Token);
            await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        }

        var infectedScanner = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        infectedScanner
            .Setup(s => s.ScanReferenceAsync(It.IsAny<ScanReferenceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ReferenceScanResult
                {
                    StoreName = "store-a",
                    ObjectKey = "file.bin",
                    Verdict = ScanVerdict.Infected,
                });
        var failingAction = new Mock<IPostScanAction>(MockBehavior.Strict);
        failingAction.SetupGet(a => a.ActionName).Returns("tagger");
        failingAction.Setup(a => a.CanHandle("store-a")).Returns(value: true);
        failingAction.Setup(a => a.ExecuteAsync(
                It.IsAny<ScanJob>(),
                It.IsAny<ScanJobResult>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("tag failed"));

        var warnLease = CreateMockLease(CreateJob());
        warnLease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var logWarnProcessor = CreateProcessor(
            infectedScanner.Object,
            sink.Object,
            options: Options.Create(
                new WorkerPipelineOptions
                {
                    PostScanActionFailureMode = PostScanActionFailureMode.LogWarning,
                    DefaultLockRenewInterval = TimeSpan.Zero,
                }),
            postScanActions: [failingAction.Object]);
        (await logWarnProcessor.ProcessAsync(warnLease.Object, ct)).Should().Be(JobProcessingOutcome.CompletedInfected);

        var retryActionLease = CreateMockLease(CreateJob());
        retryActionLease.Setup(l => l.AbandonAsync(
                It.IsAny<TimeSpan?>(),
                nameof(IOException),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var retryActionProcessor = CreateProcessor(
            infectedScanner.Object,
            sink.Object,
            options: Options.Create(
                new WorkerPipelineOptions
                {
                    PostScanActionFailureMode = PostScanActionFailureMode.TransientRetry,
                    DefaultLockRenewInterval = TimeSpan.Zero,
                }),
            postScanActions: [failingAction.Object]);
        (await retryActionProcessor.ProcessAsync(retryActionLease.Object, ct)).Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);

        var failingSink = new Mock<IVerdictSink>(MockBehavior.Strict);
        failingSink.SetupGet(s => s.SinkName).Returns("verdicts");
        failingSink.Setup(s => s.PublishAsync(
                It.IsAny<ScanJobResult>(),
                It.IsAny<VerdictPublishContext?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileScanTransientBrokerException("broker", "down"));
        var publishFailLease = CreateMockLease(CreateJob());
        publishFailLease.Setup(l => l.AbandonAsync(
                It.IsAny<TimeSpan?>(),
                "VerdictPublishFault",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        (await CreateProcessor(infectedScanner.Object, failingSink.Object, options: options)
                .ProcessAsync(publishFailLease.Object, ct))
            .Should()
            .Be(JobProcessingOutcome.AbandonedForRetry);
    }

    [Fact]
    public async Task ReferenceScannerService_CoversValidationLocalPathToctouAndStreamPathsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Mock<IPayloadStore>(MockBehavior.Strict);
        store.SetupGet(s => s.StoreName).Returns("store-a");
        store.SetupGet(s => s.ReadMode).Returns(PayloadReadMode.DirectLocalFilePath);
        var resolvedPath = "/trusted/file.bin";
        store.Setup(s => s.TryResolveTrustedLocalPath("file.bin", out resolvedPath)).Returns(value: true);

        var engine = new Mock<IScanEngine>(MockBehavior.Strict);
        engine.SetupGet(e => e.MaximumFileBytes).Returns(100);
        engine.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(value: true);

        var resolver = new PayloadStoreResolver([store.Object]);
        var svc = new ReferenceScannerService(resolver, engine.Object);

        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(null!, ct))).Should()
            .ThrowAsync<ArgumentNullException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = " ",
                    ObjectKey = "f",
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanStoreNotFoundException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = " ",
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanInvalidObjectKeyException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "f",
                    Options = new ScanEngineOptions
                    {
                        TimeoutSeconds = 0,
                    },
                },
                ct)))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "f",
                    Options = new ScanEngineOptions
                    {
                        MaxMatchesPerPattern = 0,
                    },
                },
                ct)))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "f",
                    ExpectedLength = -1,
                },
                ct)))
            .Should()
            .ThrowAsync<InvalidDataException>();
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "f",
                    ExpectedLength = 101,
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanPayloadTooLargeException>();

        store.Setup(s => s.GetMetadataAsync("neg", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadMetadata(-5, "v1"));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "neg",
                },
                ct)))
            .Should()
            .ThrowAsync<InvalidDataException>();

        store.Setup(s => s.GetMetadataAsync("ver", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadMetadata(10, "v2"));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "ver",
                    ExpectedVersion = "v1",
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanPayloadVersionMismatchException>();

        store.Setup(s => s.GetMetadataAsync("len", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadMetadata(10, "v1"));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "len",
                    ExpectedLength = 20,
                },
                ct)))
            .Should()
            .ThrowAsync<InvalidDataException>();

        store.Setup(s => s.GetMetadataAsync("big", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadMetadata(200, "v1"));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "big",
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanPayloadTooLargeException>();

        var callIndex = 0;
        store.Setup(s => s.GetMetadataAsync("file.bin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++callIndex == 1 ? new PayloadMetadata(10, "v1") : new PayloadMetadata(10, "v2"));
        engine.Setup(e => e.ScanLocalFileAsync(
                resolvedPath,
                10,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateEngineResult("yarax", ScanVerdict.Clean, scannedBytes: 10));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "file.bin",
                    ExpectedVersion = "v1",
                },
                ct)))
            .Should()
            .ThrowAsync<FileScanPayloadVersionMismatchException>();

        store.Setup(s => s.GetMetadataAsync("file.bin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadMetadata(10, "v1"));
        engine.Setup(e => e.ScanLocalFileAsync(
                resolvedPath,
                10,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateEngineResult("yarax", ScanVerdict.Clean, scannedBytes: 8));
        await ((Func<Task<ReferenceScanResult>>)(() => svc.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "store-a",
                    ObjectKey = "file.bin",
                    ExpectedVersion = "v1",
                },
                ct)))
            .Should()
            .ThrowAsync<InvalidDataException>();

        store.SetupGet(s => s.ReadMode).Returns(PayloadReadMode.StreamToSpool);
#pragma warning disable IDISP004 // Stream ownership transfers to ReferenceScannerService and is disposed via await using.
        store.Setup(s => s.OpenReadAsync("file.bin", "v1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (new MemoryStream(new byte[10]), new PayloadMetadata(10, "v1")));
#pragma warning restore IDISP004
        engine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                10,
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateEngineResult("yarax", ScanVerdict.Clean, scannedBytes: 10));

        var ok = await svc.ScanReferenceAsync(
            new ScanReferenceRequest
            {
                StoreName = "store-a",
                ObjectKey = "file.bin",
                ExpectedVersion = "v1",
                ExpectedLength = 10,
                Options = new ScanEngineOptions
                {
                    TimeoutSeconds = 10,
                    MaxMatchesPerPattern = 5,
                },
            },
            ct);
        ok.Verdict.Should().Be(ScanVerdict.Clean);
        ok.ScannedBytes.Should().Be(10);
    }

    [Fact]
    public async Task StoragePayloadStoreAdapter_CoversExceptionMappingStreamMembersAndLocalPathsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var blankStorage = new Mock<IReadStorage>(MockBehavior.Strict);
        blankStorage.SetupGet(s => s.StoreName).Returns(" ");
        ((Action)(() => _ = new StoragePayloadStoreAdapter(blankStorage.Object))).Should().Throw<ArgumentException>();
        ((Action)(() => _ = new StoragePayloadStoreAdapter(null!))).Should().Throw<ArgumentNullException>();

        var remote = new Mock<IReadStorage>(MockBehavior.Strict);
        remote.SetupGet(s => s.StoreName).Returns("s3-in");
        var adapter = new StoragePayloadStoreAdapter(remote.Object);
        adapter.InnerStorage.Should().BeSameAs(remote.Object);
        adapter.ReadMode.Should().Be(PayloadReadMode.StreamToSpool);
        adapter.TryResolveTrustedLocalPath("k", out var path).Should().BeFalse();
        path.Should().BeEmpty();

        foreach (var (error, expectedType) in new (StorageError, Type)[]
                 {
                     (StorageError.NotFound, typeof(FileScanPayloadNotFoundException)),
                     (StorageError.InvalidObjectKey, typeof(FileScanInvalidObjectKeyException)),
                     (StorageError.InvalidRequest, typeof(FileScanInvalidObjectKeyException)),
                     (StorageError.PreconditionFailed, typeof(FileScanPayloadVersionMismatchException)),
                     (StorageError.Unavailable, typeof(FileScanTransientStorageException)),
                 })
        {
            remote.Setup(s => s.GetMetadataAsync("err", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new StorageException(error, "boom", "s3-in", "err"));
            var metaAct = () => adapter.GetMetadataAsync("err", ct);
            (await metaAct.Should().ThrowAsync<FileScanException>()).Which.Should().BeOfType(expectedType);

            remote.Setup(s => s.OpenReadAsync(It.IsAny<StorageReadRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new StorageException(error, "boom", "s3-in", "err"));
            var openAct = () => adapter.OpenReadAsync("err", "v1", ct);
            (await openAct.Should().ThrowAsync<FileScanException>()).Which.Should().BeOfType(expectedType);
        }

        var payloadBytes = Encoding.UTF8.GetBytes("hello-world");
#pragma warning disable IDISP004 // StorageReadResult ownership transfers to adapter stream and is disposed below.
        remote.Setup(s => s.OpenReadAsync(It.IsAny<StorageReadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StorageReadResult(new MemoryStream(payloadBytes), version: "v9"));
#pragma warning restore IDISP004

        var (ownedStream, meta) = await adapter.OpenReadAsync("ok", "v9", ct);
        await using (ownedStream)
        {
            meta.Length.Should().Be(payloadBytes.Length);
            meta.Version.Should().Be("v9");
            ExerciseSyncStreamMembers(ownedStream, payloadBytes.Length);

            var buf = new byte[5];
            await ownedStream.FlushAsync(ct);
            (await ownedStream.ReadAsync(buf.AsMemory(0, 1), ct)).Should().Be(1);
#pragma warning disable CA1835 // Deliberately testing the byte[] ReadAsync override on StorageResultOwnedStream.
            (await ownedStream.ReadAsync(buf, 0, 5, ct)).Should().Be(5);
#pragma warning restore CA1835
        }

#pragma warning disable IDISP004 // StorageReadResult ownership transfers to adapter stream and is disposed below.
        remote.Setup(s => s.OpenReadAsync(It.IsAny<StorageReadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StorageReadResult(
                new MemoryStream(payloadBytes),
                metadata: new StorageObjectMetadata("s3-in", "ok", payloadBytes.Length, Version: "v2")));
#pragma warning restore IDISP004
        var (ownedStream2, meta2) = await adapter.OpenReadAsync("ok", expectedVersion: null, ct);
        meta2.Version.Should().Be("v2");
        DisposeStreamSynchronously(ownedStream2);

        var localMock = new Mock<ILocalFileStorage>(MockBehavior.Strict);
        localMock.SetupGet(s => s.StoreName).Returns("fs-in");
        localMock.SetupGet(l => l.SupportsDirectLocalPath).Returns(value: true);
        var localPath = "/local/a.bin";
        localMock.Setup(l => l.TryResolveTrustedLocalPath("a.bin", out localPath)).Returns(value: true);
        string dummy;
        localMock.Setup(l => l.TryResolveTrustedLocalPath("bad", out dummy))
            .Throws(new StorageException(StorageError.InvalidObjectKey, "invalid", "fs-in", "bad"));

        var localAdapter = new StoragePayloadStoreAdapter(localMock.Object);
        localAdapter.ReadMode.Should().Be(PayloadReadMode.DirectLocalFilePath);
        localAdapter.TryResolveTrustedLocalPath("a.bin", out var resolved).Should().BeTrue();
        resolved.Should().Be(localPath);
        ((Action)(() => localAdapter.TryResolveTrustedLocalPath("bad", out _))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
    }

    [Fact]
    public async Task StorageObjectTagPostScanAction_CoversValidationCustomKeysAndLongVersionSanitizationAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var blank = new Mock<IObjectTagStorage>(MockBehavior.Strict);
        blank.SetupGet(s => s.StoreName).Returns(" ");
        ((Action)(() => _ = new StorageObjectTagPostScanAction(blank.Object))).Should().Throw<ArgumentException>();
        ((Action)(() => _ = new StorageObjectTagPostScanAction(null!))).Should().Throw<ArgumentNullException>();

        IReadOnlyDictionary<string, string>? capturedTags = null;
        var tagStorage = new Mock<IObjectTagStorage>(MockBehavior.Strict);
        tagStorage.SetupGet(s => s.StoreName).Returns("blob-in");
        tagStorage.Setup(s => s.SetTagsAsync(
                "a/b.txt",
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                "v1",
                It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyDictionary<string, string>, string?, CancellationToken>((
                _,
                tags,
                _,
                _) => capturedTags = tags)
            .Returns(Task.CompletedTask);

        var action = new StorageObjectTagPostScanAction(
            tagStorage.Object,
            new StorageObjectTagPostScanActionOptions
            {
                ActionName = "custom-action",
                VerdictTagKey = "v-key",
                EngineVersionsTagKey = "e-key",
                ScannedAtTagKey = "t-key",
            });
        action.ActionName.Should().Be("custom-action");
        action.CanHandle(" BLOB-IN ").Should().BeTrue();
        action.CanHandle("other").Should().BeFalse();

        var longVersion = new string('x', 300) + ";extra";
        await action.ExecuteAsync(
            CreateJob(storeName: "blob-in", objectKey: "a/b.txt"),
            new ScanJobResult
            {
                JobId = "j1",
                StoreName = "blob-in",
                ObjectKey = "a/b.txt",
                ScannedVersion = "v1",
                Verdict = ScanVerdict.Clean,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Engines = [CreateEngineResult("yarax", ScanVerdict.Clean, rulesVersion: longVersion)],
            },
            ct);

        capturedTags.Should().NotBeNull();
        capturedTags["v-key"].Should().Be("clean");
        capturedTags["e-key"].Should().HaveLength(256);
        capturedTags["e-key"].Should().NotContain(",");
        capturedTags["e-key"].Should().NotContain(";");

        await action.ExecuteAsync(
            CreateJob(storeName: "blob-in", objectKey: "a/b.txt"),
            new ScanJobResult
            {
                JobId = "j1",
                StoreName = "blob-in",
                ObjectKey = "a/b.txt",
                ScannedVersion = "v1",
                Verdict = ScanVerdict.Infected,
                CompletedAtUtc = DateTimeOffset.UtcNow,
            },
            ct);
        capturedTags.Should().NotContainKey("e-key");
    }

    [Fact]
    public async Task MessagingAdaptersAndPayloadParser_CoverAllFormatsAndTransientWrappingAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        ScanJobPayloadParser.TryParse(ReadOnlyMemory<byte>.Empty, headers: null, options: null, out _, out var emptyErr)
            .Should()
            .BeFalse();
        emptyErr.Should().Contain("empty");

        ScanJobPayloadParser.TryParse(
                "{\"JobId\":\"j1\"}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.ScanJob,
                },
                out _,
                out var missingFieldsErr)
            .Should()
            .BeFalse();
        missingFieldsErr.Should().Contain("missing required");

        ScanJobPayloadParser.TryParse(
                "{\"JobId\":\"j1\",\"StoreName\":\" \",\"ObjectKey\":\"k1\"}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.ScanJob,
                },
                out _,
                out var blankFieldsErr)
            .Should()
            .BeFalse();
        blankFieldsErr.Should().Contain("missing required");

        ScanJobPayloadParser.TryParse(
                "{\"JobId\":\"j1\",\"StoreName\":\"s1\",\"ObjectKey\":\"k1\"}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.ScanJob,
                    DefaultReplySinkName = " verdicts ",
                },
                out var parsedJob,
                out _)
            .Should()
            .BeTrue();
        parsedJob!.ReplySinkName.Should().Be("verdicts");

        ScanJobPayloadParser.TryParse(
                "{}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.AzureEventGridBlobCreated,
                },
                out _,
                out _)
            .Should()
            .BeFalse();
        ScanJobPayloadParser.TryParse(
                "{}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.AwsS3EventNotification,
                },
                out _,
                out _)
            .Should()
            .BeFalse();
        ScanJobPayloadParser.TryParse(
                "{}",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.GcsNotification,
                },
                out _,
                out _)
            .Should()
            .BeFalse();
        ScanJobPayloadParser.TryParse(
                "not-matching",
                headers: null,
                new ScanJobSourceMappingOptions
                {
                    MessageFormat = ScanJobMessageFormat.Auto,
                },
                out _,
                out var autoErr)
            .Should()
            .BeFalse();
        autoErr.Should().Contain("did not match");

        const string azureNoId =
            """{"eventType":"Microsoft.Storage.BlobCreated","subject":"/blobServices/default/containers/c1/blobs/path/file.bin","data":{"url":"https://acct.blob.core.windows.net/c1/path/file.bin","contentLength":42}}""";
        AzureBlobCreatedEventParser.TryParse(
                azureNoId,
                "default-store",
                containerStoreMappings: null,
                "sink",
                out var azJob,
                out _)
            .Should()
            .BeTrue();
        azJob!.JobId.Should().NotBeNullOrWhiteSpace();
        azJob.ReplySinkName.Should().Be("sink");

        const string s3NoId =
            """{"Records":[{"eventSource":"aws:s3","eventName":"ObjectCreated:Put","s3":{"bucket":{"name":"b1"},"object":{"key":"a+b.txt","size":12}}}]}""";
        AwsS3EventNotificationParser.TryParse(
                s3NoId,
                "default-store",
                bucketStoreMappings: null,
                "sink",
                out var s3Job,
                out _)
            .Should()
            .BeTrue();
        s3Job!.JobId.Should().NotBeNullOrWhiteSpace();
        s3Job.ObjectKey.Should().Be("a b.txt");

        const string gcsNoId = """{"bucket":"gcs-b","name":"doc.pdf","size":"15","generation":"123"}""";
        var gcsHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eventType"] = "OBJECT_FINALIZE",
        };
        GcsObjectFinalizeEventParser.TryParse(
                gcsNoId,
                gcsHeaders,
                "default-store",
                bucketStoreMappings: null,
                "sink",
                out var gcsJob,
                out _)
            .Should()
            .BeTrue();
        gcsJob!.JobId.Should().NotBeNullOrWhiteSpace();

        // Auto-detect all three cloud event formats through ScanJobPayloadParser
        var autoOpts = new ScanJobSourceMappingOptions
        {
            MessageFormat = ScanJobMessageFormat.Auto,
            DefaultStoreName = "default-store",
        };
        ScanJobPayloadParser.TryParse(azureNoId, headers: null, autoOpts, out var autoAz, out _).Should().BeTrue();
        autoAz!.ObjectKey.Should().Be("path/file.bin");
        ScanJobPayloadParser.TryParse(s3NoId, headers: null, autoOpts, out var autoS3, out _).Should().BeTrue();
        autoS3!.ObjectKey.Should().Be("a b.txt");
        ScanJobPayloadParser.TryParse(gcsNoId, gcsHeaders, autoOpts, out var autoGcs, out _).Should().BeTrue();
        autoGcs!.ObjectKey.Should().Be("doc.pdf");

        var innerLease = new Mock<IMessageLease>(MockBehavior.Strict);
        innerLease.SetupGet(l => l.DeliveryId).Returns("del-1");
        innerLease.SetupGet(l => l.DeliveryCount).Returns(3);
        innerLease.SetupGet(l => l.TraceParent).Returns("tp");
        innerLease.SetupGet(l => l.TraceState).Returns("ts");
        innerLease.SetupGet(l => l.RecommendedRenewInterval).Returns(TimeSpan.FromSeconds(5));
        innerLease.SetupGet(l => l.Body).Returns(Encoding.UTF8.GetBytes("{invalid"));
        innerLease.SetupGet(l => l.Headers).Returns(new Dictionary<string, string>(StringComparer.Ordinal));
        innerLease.Setup(l => l.RenewLockAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException("r1", "renew fail"));
        innerLease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException(string.Empty, "complete fail"));
        innerLease.Setup(l => l.AbandonAsync(It.IsAny<TimeSpan?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException("r1", "abandon fail"));
        innerLease.Setup(l => l.DeadLetterAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException("dlq fail"));
        innerLease.Setup(l => l.DisposeAsync()).Returns(ValueTask.CompletedTask);

        await using (var adaptedLease = new MessagingScanJobLease(innerLease.Object))
        {
            adaptedLease.DeliveryId.Should().Be("del-1");
            adaptedLease.DeliveryCount.Should().Be(3);
            adaptedLease.TraceParent.Should().Be("tp");
            adaptedLease.TraceState.Should().Be("ts");
            adaptedLease.RecommendedRenewInterval.Should().Be(TimeSpan.FromSeconds(5));
            adaptedLease.Job.Should().BeNull();
            adaptedLease.ParseFailureReason.Should().NotBeNullOrWhiteSpace();

            (await ((Func<Task>)(() => adaptedLease.RenewLockAsync(ct))).Should()
                    .ThrowAsync<FileScanTransientBrokerException>())
                .Which.BrokerName.Should()
                .Be("r1");
            await ((Func<Task>)(() => adaptedLease.CompleteAsync(ct))).Should()
                .ThrowAsync<FileScanTransientBrokerException>();
            (await ((Func<Task>)(() => adaptedLease.AbandonAsync(TimeSpan.Zero, "r", ct))).Should()
                    .ThrowAsync<FileScanTransientBrokerException>())
                .Which.BrokerName.Should()
                .Be("r1");
            (await ((Func<Task>)(() => adaptedLease.DeadLetterAsync("r", "d", ct))).Should()
                    .ThrowAsync<FileScanTransientBrokerException>())
                .Which.BrokerName.Should()
                .Be("messaging");
        }

        var innerSource = new Mock<IMessageSource>(MockBehavior.Strict);
        innerSource.SetupGet(s => s.SourceName).Returns("src-a");
        innerSource.Setup(s => s.ReceiveAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var scanSource = new MessagingScanJobSource(innerSource.Object);
        scanSource.SourceName.Should().Be("src-a");
        (await scanSource.ReceiveAsync(1, TimeSpan.Zero, ct)).Should().BeEmpty();

        innerSource.Setup(s => s.ReceiveAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException("recv fail"));
        var recvAct = () => scanSource.ReceiveAsync(1, TimeSpan.Zero, ct);
        (await recvAct.Should().ThrowAsync<FileScanTransientBrokerException>())
            .Which.BrokerName.Should()
            .Be("src-a");

        var innerPub = new Mock<IMessagePublisher>(MockBehavior.Strict);
        innerPub.SetupGet(p => p.PublisherName).Returns("pub-a");
        innerPub.Setup(p => p.PublishAsync(It.IsAny<OutboundMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TransientBrokerException("pub fail"));
        var verdictSink = new MessagingVerdictSink(innerPub.Object);
        verdictSink.SinkName.Should().Be("pub-a");
        await ((Func<Task>)(() => verdictSink.PublishAsync(null!, context: null, ct))).Should()
            .ThrowAsync<ArgumentNullException>();
        (await ((Func<Task>)(() => verdictSink.PublishAsync(
                    new ScanJobResult
                    {
                        JobId = "j1",
                        CorrelationId = "c1",
                        StoreName = "s1",
                        ObjectKey = "k1",
                        Verdict = ScanVerdict.Clean,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                    },
                    new VerdictPublishContext("tp", "ts"),
                    ct))).Should()
                .ThrowAsync<FileScanTransientBrokerException>())
            .Which.BrokerName.Should()
            .Be("pub-a");
    }

    private static async Task<ReferenceScanResult> DelayScanAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), token);
        return new ReferenceScanResult
        {
            Verdict = ScanVerdict.Clean,
        };
    }

    private static void ExerciseSyncStreamMembers(
        Stream stream,
        long expectedLength)
    {
        stream.CanRead.Should().BeTrue();
        stream.CanSeek.Should().BeTrue();
        stream.CanWrite.Should().BeFalse();
        stream.Length.Should().Be(expectedLength);
        stream.Position = 0;
        stream.Flush();

        var buf = new byte[5];
        stream.Read(buf, 0, 5).Should().Be(5);
        stream.Position.Should().Be(5);
        stream.Seek(0, SeekOrigin.Begin).Should().Be(0);
        stream.Read(buf.AsSpan()).Should().Be(5);
        stream.Position = 0;

        ((Action)(() => stream.SetLength(1))).Should().Throw<NotSupportedException>();
        ((Action)(() => stream.Write(buf, 0, 1))).Should().Throw<NotSupportedException>();
    }

    private static void DisposeStreamSynchronously(Stream stream)
    {
#pragma warning disable IDISP007 // Helper intentionally exercises synchronous Dispose on the owned test stream.
        stream.Dispose();
        stream.Dispose();
#pragma warning restore IDISP007
    }

    private static ScanJob CreateJob(
        string jobId = "job-1",
        string storeName = "store-a",
        string objectKey = "file.bin",
        string? replySink = "verdicts",
        long? expectedLength = null) =>
        new()
        {
            JobId = jobId,
            CorrelationId = "corr-1",
            StoreName = storeName,
            ObjectKey = objectKey,
            ReplySinkName = replySink,
            ExpectedLength = expectedLength,
        };

    private static ScanEngineResult CreateEngineResult(
        string engineName,
        ScanVerdict verdict,
        long scannedBytes = 0,
        string? rulesVersion = null) =>
        new(
            EngineName: engineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: rulesVersion,
            Findings: []);

    private static Mock<IVerdictSink> CreateMockSink(
        string name,
        Action<ScanJobResult>? onPublish = null)
    {
        var mock = new Mock<IVerdictSink>(MockBehavior.Strict);
        mock.SetupGet(s => s.SinkName).Returns(name);
        mock.Setup(s => s.PublishAsync(
                It.IsAny<ScanJobResult>(),
                It.IsAny<VerdictPublishContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<ScanJobResult, VerdictPublishContext?, CancellationToken>((
                r,
                _,
                _) => onPublish?.Invoke(r))
            .Returns(Task.CompletedTask);
        return mock;
    }

    private static Mock<IScanJobLease> CreateMockLease(
        ScanJob job,
        int deliveryCount = 1)
    {
        var mock = new Mock<IScanJobLease>(MockBehavior.Strict);
        mock.SetupGet(l => l.DeliveryId).Returns(string.Create(CultureInfo.InvariantCulture, $"del-{deliveryCount}"));
        mock.SetupGet(l => l.DeliveryCount).Returns(deliveryCount);
        mock.SetupGet(l => l.TraceParent).Returns((string?)null);
        mock.SetupGet(l => l.TraceState).Returns((string?)null);
        mock.SetupGet(l => l.RecommendedRenewInterval).Returns((TimeSpan?)null);
        mock.SetupGet(l => l.Job).Returns(job);
        return mock;
    }

    private static ScanJobProcessor CreateProcessor(
        IReferenceScannerService scanner,
        IVerdictSink sink,
        IOptions<WorkerPipelineOptions>? options = null,
        ISpoolCapacityMonitor? spoolMonitor = null,
        IEnumerable<IPostScanAction>? postScanActions = null)
    {
        var engine = new Mock<IScanEngine>(MockBehavior.Strict);
        engine.SetupGet(e => e.MaximumFileBytes).Returns(1024 * 1024);
        var resolver = new VerdictSinkResolver([sink]);
        return new ScanJobProcessor(
            scanner,
            resolver,
            engine.Object,
            options,
            spoolMonitor,
            postScanActions);
    }
}
