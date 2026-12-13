using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

#pragma warning disable SCS0018, SEC0112, SEC0116 // Unit tests manage isolated temp directories under Path.GetTempPath().

namespace AdaskoTheBeAsT.FileScan.Core.Test;

public sealed class AbstractionsCoverageTests : IDisposable
{
    private readonly string _tempRoot;

    public AbstractionsCoverageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filescan-abs-cov-{Guid.NewGuid():N}");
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
    public void ScanJobSerializer_RoundTripsStringAndUtf8AndHandlesErrors()
    {
        var job = new ScanJob
        {
            JobId = "job-1",
            StoreName = "store-a",
            ObjectKey = "folder/file.bin",
        };
        var result = new ScanJobResult
        {
            JobId = "job-1",
            StoreName = "store-a",
            ObjectKey = "folder/file.bin",
            Verdict = ScanVerdict.Clean,
            Engines =
            [
                CreateEngineResult(" ", ScanVerdict.Clean),
                CreateEngineResult("yarax", ScanVerdict.Clean),
                CreateEngineResult("clamav", ScanVerdict.Clean, rulesVersion: "27541"),
            ],
        };

        result.GetEngineVersionsSummary().Should().Be("yarax,clamav:27541");
        (result with
            {
                Engines = [],
            }).GetEngineVersionsSummary()
            .Should()
            .BeNull();
        (result with
            {
                Engines = [CreateEngineResult("  ", ScanVerdict.Clean)],
            }).GetEngineVersionsSummary()
            .Should()
            .BeNull();

        new ReferenceScanResult
            {
                Verdict = ScanVerdict.Infected,
            }.IsMatch.Should()
            .BeTrue();
        new ReferenceScanResult
            {
                Verdict = ScanVerdict.Clean,
            }.IsMatch.Should()
            .BeFalse();
        new ScanResponse
            {
                Verdict = ScanVerdict.Infected,
            }.IsMatch.Should()
            .BeTrue();
        new ScanResponse
            {
                Verdict = ScanVerdict.Clean,
            }.IsMatch.Should()
            .BeFalse();

        var jobJson = ScanJobSerializer.SerializeJob(job);
        var jobBytes = ScanJobSerializer.SerializeJobToUtf8Bytes(job);
        var resJson = ScanJobSerializer.SerializeResult(result);
        var resBytes = ScanJobSerializer.SerializeResultToUtf8Bytes(result);

        ScanJobSerializer.TryDeserializeJob(jobJson, out var j1, out var e1).Should().BeTrue();
        j1!.JobId.Should().Be("job-1");
        e1.Should().BeNull();

        ScanJobSerializer.TryDeserializeJob(jobBytes, out var j2, out var e2).Should().BeTrue();
        j2!.ObjectKey.Should().Be("folder/file.bin");
        e2.Should().BeNull();

        ScanJobSerializer.TryDeserializeResult(resJson, out var r1, out var e3).Should().BeTrue();
        r1!.Verdict.Should().Be(ScanVerdict.Clean);
        e3.Should().BeNull();

        ScanJobSerializer.TryDeserializeResult(resBytes, out var r2, out var e4).Should().BeTrue();
        r2!.JobId.Should().Be("job-1");
        e4.Should().BeNull();

        ScanJobSerializer.TryDeserializeJob("   ", out _, out var errEmptyJob).Should().BeFalse();
        errEmptyJob.Should().Contain("empty");
        ScanJobSerializer.TryDeserializeJob("null", out _, out var errNullJob).Should().BeFalse();
        errNullJob.Should().Contain("null");
        ScanJobSerializer.TryDeserializeJob("{bad", out _, out var errBadJob).Should().BeFalse();
        errBadJob.Should().Contain("Invalid");

        ScanJobSerializer.TryDeserializeJob(ReadOnlySpan<byte>.Empty, out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeJob("null"u8, out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeJob("{bad"u8, out _, out _).Should().BeFalse();

        ScanJobSerializer.TryDeserializeResult(string.Empty, out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeResult("null", out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeResult("{bad", out _, out _).Should().BeFalse();

        ScanJobSerializer.TryDeserializeResult(ReadOnlySpan<byte>.Empty, out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeResult("null"u8, out _, out _).Should().BeFalse();
        ScanJobSerializer.TryDeserializeResult("{bad"u8, out _, out _).Should().BeFalse();

        ((Action)(() => ScanJobSerializer.SerializeJob(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ScanJobSerializer.SerializeJobToUtf8Bytes(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ScanJobSerializer.SerializeResult(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ScanJobSerializer.SerializeResultToUtf8Bytes(null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void FileScanTelemetry_CoversActivitiesAndMetricsWithAndWithoutListener()
    {
        FileScanTelemetry.ExtractTraceContext().Should().Be((null, null));
        using (var noListenerAct = FileScanTelemetry.StartEngineScanActivity("yarax"))
        {
            noListenerAct.Should().BeNull();
        }

        var cleanResult = CreateEngineResult(
            "yarax",
            ScanVerdict.Clean,
            scannedBytes: 128,
            rulesVersion: "v1",
            duration: TimeSpan.FromMilliseconds(12));
        FileScanTelemetry.RecordEngineScanResult(activity: null, cleanResult);
        FileScanTelemetry.RecordJobOutcome(activity: null, "clean", 10.5, ScanVerdict.Clean);
        FileScanTelemetry.RecordVerdictPublished(activity: null, "sink-a", succeeded: true);

        var startedActivities = new List<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo =
                source => string.Equals(source.Name, FileScanTelemetry.ActivitySourceName, StringComparison.Ordinal),
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => startedActivities.Add(a),
        };
        ActivitySource.AddActivityListener(activityListener);

        var measurements = new List<string>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (
                instrument,
                listener) =>
            {
                if (string.Equals(instrument.Meter.Name, FileScanTelemetry.MeterName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meterListener.SetMeasurementEventCallback<long>((
            inst,
            _,
            _,
            _) => measurements.Add(inst.Name));
        meterListener.SetMeasurementEventCallback<double>((
            inst,
            _,
            _,
            _) => measurements.Add(inst.Name));
        meterListener.Start();

        const string traceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        using (var jobWithParent = FileScanTelemetry.StartJobActivity(
                   "process",
                   traceParent,
                   "vendor=1",
                   jobId: "j-1",
                   correlationId: "c-1",
                   storeName: "s-1"))
        {
            jobWithParent.Should().NotBeNull();
            var (tp, ts) = FileScanTelemetry.ExtractTraceContext(jobWithParent);
            tp.Should().NotBeNullOrWhiteSpace();
            ts.Should().Be("vendor=1");
            FileScanTelemetry.RecordJobOutcome(jobWithParent, "failed", 25.0, ScanVerdict.Failed, "EngineUnavailable");
            jobWithParent.Status.Should().Be(ActivityStatusCode.Error);
        }

        using (var jobNoParent = FileScanTelemetry.StartJobActivity(
                   "process-no-parent",
                   traceParent: "not-a-traceparent"))
        {
            jobNoParent.Should().NotBeNull();
            FileScanTelemetry.RecordJobOutcome(jobNoParent, "dead_lettered", 1.0);
            jobNoParent.Status.Should().Be(ActivityStatusCode.Error);
            FileScanTelemetry.RecordJobOutcome(jobNoParent, "retried", 2.0);
            jobNoParent.Status.Should().Be(ActivityStatusCode.Error);
            FileScanTelemetry.RecordJobOutcome(jobNoParent, "clean", 3.0, ScanVerdict.Clean);
            jobNoParent.Status.Should().Be(ActivityStatusCode.Ok);
        }

        using (var engineAct = FileScanTelemetry.StartEngineScanActivity("clamav", expectedBytes: 512))
        {
            engineAct.Should().NotBeNull();
            FileScanTelemetry.RecordEngineScanResult(engineAct, cleanResult);
            engineAct.Status.Should().Be(ActivityStatusCode.Ok);

            var failedResult = CreateEngineResult(
                "clamav",
                ScanVerdict.Failed,
                scannedBytes: -1,
                failureCode: ScanFailureCode.EngineUnavailable);
            FileScanTelemetry.RecordEngineScanResult(engineAct, failedResult);
            engineAct.Status.Should().Be(ActivityStatusCode.Error);
        }

        using (var engineActNoBytes = FileScanTelemetry.StartEngineScanActivity("yarax"))
        {
            engineActNoBytes.Should().NotBeNull();
        }

        using (var publishAct = FileScanTelemetry.StartVerdictPublishActivity("verdicts", "j-1", ScanVerdict.Infected))
        {
            publishAct.Should().NotBeNull();
            FileScanTelemetry.RecordVerdictPublished(publishAct, "verdicts", succeeded: false);
            publishAct.Status.Should().Be(ActivityStatusCode.Error);
            FileScanTelemetry.RecordVerdictPublished(publishAct, "verdicts", succeeded: true);
            publishAct.Status.Should().Be(ActivityStatusCode.Ok);
        }

        startedActivities.Should().NotBeEmpty();
        measurements.Should().Contain("filescan.scans.total");
        measurements.Should().Contain("filescan.jobs.total");
        measurements.Should().Contain("filescan.verdicts.published.total");
    }

    [Fact]
    public void AllFileScanExceptions_SupportAllConstructorsAndProperties()
    {
        var inner = new InvalidOperationException("inner");

        var base1 = new FileScanException();
        var base2 = new FileScanException("msg");
        var base3 = new FileScanException("msg", inner);
        base1.Message.Should().NotBeNullOrWhiteSpace();
        base2.Message.Should().Be("msg");
        base3.InnerException.Should().BeSameAs(inner);

        var key1 = new FileScanInvalidObjectKeyException();
        var key2 = new FileScanInvalidObjectKeyException("msg");
        var key3 = new FileScanInvalidObjectKeyException("msg", inner);
        var key4 = new FileScanInvalidObjectKeyException("s", "k", "bad");
        key1.StoreName.Should().BeNull();
        key2.Message.Should().Be("msg");
        key3.InnerException.Should().BeSameAs(inner);
        key4.StoreName.Should().Be("s");
        key4.ObjectKey.Should().Be("k");

        var nf1 = new FileScanPayloadNotFoundException();
        var nf2 = new FileScanPayloadNotFoundException("msg");
        var nf3 = new FileScanPayloadNotFoundException("msg", inner);
        var nf4 = new FileScanPayloadNotFoundException("s", "k");
        nf1.ObjectKey.Should().BeNull();
        nf2.Message.Should().Be("msg");
        nf3.InnerException.Should().BeSameAs(inner);
        nf4.StoreName.Should().Be("s");
        nf4.ObjectKey.Should().Be("k");

        var tl1 = new FileScanPayloadTooLargeException();
        var tl2 = new FileScanPayloadTooLargeException("msg");
        var tl3 = new FileScanPayloadTooLargeException("msg", inner);
        var tl4 = new FileScanPayloadTooLargeException(100, 200);
        tl1.MaximumBytes.Should().Be(0);
        tl2.Message.Should().Be("msg");
        tl3.InnerException.Should().BeSameAs(inner);
        tl4.MaximumBytes.Should().Be(100);
        tl4.ActualBytes.Should().Be(200);

        var vm1 = new FileScanPayloadVersionMismatchException();
        var vm2 = new FileScanPayloadVersionMismatchException("msg");
        var vm3 = new FileScanPayloadVersionMismatchException("msg", inner);
        var vm4 = new FileScanPayloadVersionMismatchException("s", "k", "v1", "v2");
        vm1.ExpectedVersion.Should().BeNull();
        vm2.Message.Should().Be("msg");
        vm3.InnerException.Should().BeSameAs(inner);
        vm4.StoreName.Should().Be("s");
        vm4.ObjectKey.Should().Be("k");
        vm4.ExpectedVersion.Should().Be("v1");
        vm4.ActualVersion.Should().Be("v2");

        var sb1 = new FileScanStagingBusyException();
        var sb2 = new FileScanStagingBusyException("msg");
        var sb3 = new FileScanStagingBusyException("msg", inner);
        var sb4 = new FileScanStagingBusyException(10, 5, 2, 2);
        sb1.RequiredBytes.Should().Be(0);
        sb2.Message.Should().Be("msg");
        sb3.InnerException.Should().BeSameAs(inner);
        sb4.RequiredBytes.Should().Be(10);
        sb4.AvailableBytes.Should().Be(5);
        sb4.ActiveSpools.Should().Be(2);
        sb4.MaxConcurrentSpools.Should().Be(2);

        var snf1 = new FileScanStoreNotFoundException();
        var snf2 = new FileScanStoreNotFoundException("s1");
        var snf3 = new FileScanStoreNotFoundException("msg", inner);
        snf1.StoreName.Should().BeNull();
        snf2.StoreName.Should().Be("s1");
        snf3.InnerException.Should().BeSameAs(inner);

        var tb1 = new FileScanTransientBrokerException();
        var tb2 = new FileScanTransientBrokerException("msg");
        var tb3 = new FileScanTransientBrokerException("msg", inner);
        var tb4 = new FileScanTransientBrokerException("rabbit", "retry", inner);
        tb1.BrokerName.Should().BeNull();
        tb2.Message.Should().Be("msg");
        tb3.InnerException.Should().BeSameAs(inner);
        tb4.BrokerName.Should().Be("rabbit");
        tb4.InnerException.Should().BeSameAs(inner);

        var ts1 = new FileScanTransientStorageException();
        var ts2 = new FileScanTransientStorageException("msg");
        var ts3 = new FileScanTransientStorageException("msg", inner);
        var ts4 = new FileScanTransientStorageException("s", "k", "retry", inner);
        ts1.StoreName.Should().BeNull();
        ts2.Message.Should().Be("msg");
        ts3.InnerException.Should().BeSameAs(inner);
        ts4.StoreName.Should().Be("s");
        ts4.ObjectKey.Should().Be("k");

        var vs1 = new FileScanVerdictSinkNotFoundException();
        var vs2 = new FileScanVerdictSinkNotFoundException("sink1");
        var vs3 = new FileScanVerdictSinkNotFoundException("msg", inner);
        vs1.SinkName.Should().BeNull();
        vs2.SinkName.Should().Be("sink1");
        vs3.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void ObjectKeyValidator_ValidatesAllErrorPathsAndValidKeys()
    {
        ObjectKeyValidator.ValidateAndNormalize("s", "  a/b/c.txt  ").Should().Be("a/b/c.txt");

        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", objectKey: null))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "   "))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "abcdef", maxLength: 3))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "/leading"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "a\\b"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "a\0b"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "a//b"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "a/./b"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
        ((Action)(() => ObjectKeyValidator.ValidateAndNormalize("s", "a/../b"))).Should()
            .Throw<FileScanInvalidObjectKeyException>();
    }

    [Fact]
    public void ScanVerdictPrecedence_RanksCombinesAndFlattensNestedResults()
    {
        ScanVerdictPrecedence.Rank(ScanVerdict.Clean).Should().Be(0);
        ScanVerdictPrecedence.Rank(ScanVerdict.Failed).Should().Be(1);
        ScanVerdictPrecedence.Rank(ScanVerdict.Incomplete).Should().Be(2);
        ScanVerdictPrecedence.Rank(ScanVerdict.Infected).Should().Be(3);
        ScanVerdictPrecedence.Rank((ScanVerdict)999).Should().Be(1);

        ScanVerdictPrecedence.Combine(ScanVerdict.Clean, ScanVerdict.Failed).Should().Be(ScanVerdict.Failed);
        ScanVerdictPrecedence.Combine(ScanVerdict.Infected, ScanVerdict.Incomplete).Should().Be(ScanVerdict.Infected);

        var leaf1 = CreateEngineResult("e1", ScanVerdict.Clean);
        var leaf2 = CreateEngineResult("e2", ScanVerdict.Infected);
        var mid = CreateEngineResult("mid", ScanVerdict.Infected, subResults: [leaf2]);
        var root = CreateEngineResult("root", ScanVerdict.Infected, subResults: [leaf1, mid]);

        ScanVerdictPrecedence.FlattenResults(leaf1).Should().ContainSingle().Which.EngineName.Should().Be("e1");
        ScanVerdictPrecedence.FlattenResults(root).Select(r => r.EngineName).Should().Equal("e1", "e2");
    }

    [Fact]
    public void FileScanSpoolOptions_ValidateRejectsInvalidValues()
    {
        ((Action)(() => new FileScanSpoolOptions
            {
                TempDirectory = " ",
            }.Validate())).Should()
            .Throw<InvalidOperationException>();
        ((Action)(() => new FileScanSpoolOptions
            {
                MaxInMemoryScanBytes = 0,
            }.Validate())).Should()
            .Throw<InvalidOperationException>();
        ((Action)(() => new FileScanSpoolOptions
            {
                SpoolBudgetBytes = 0,
            }.Validate())).Should()
            .Throw<InvalidOperationException>();
        ((Action)(() => new FileScanSpoolOptions
            {
                MaxConcurrentSpools = 0,
            }.Validate())).Should()
            .Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task FileScanSpoolManager_CoversReservationExpansionCleanupAndErrorPathsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingDir = Path.Combine(_tempRoot, "not-yet-created");
        var disabledCleanupManager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = _tempRoot,
                    CleanupAbandonedSpoolFilesOnStartup = false,
                }));
        disabledCleanupManager.CleanupAbandonedSpoolFiles().Should().Be(0);
        disabledCleanupManager.TempDirectory.Should().Be(_tempRoot);
        disabledCleanupManager.MaxInMemoryScanBytes.Should().Be(FileScanSpoolOptions.DefaultMaxInMemoryScanBytes);
        disabledCleanupManager.SpoolBudgetBytes.Should().Be(FileScanSpoolOptions.DefaultSpoolBudgetBytes);
        disabledCleanupManager.MaxConcurrentSpools.Should().Be(FileScanSpoolOptions.DefaultMaxConcurrentSpools);

        var nonExistentDirManager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = missingDir,
                    SpoolBudgetBytes = 64,
                    MaxConcurrentSpools = 1,
                }));
        nonExistentDirManager.CleanupAbandonedSpoolFiles().Should().Be(0);

        var spoolDir = Path.Combine(_tempRoot, "spool");
        Directory.CreateDirectory(spoolDir);
        var abandoned = Path.Combine(spoolDir, "filescan-spool-old.tmp");
        await File.WriteAllTextAsync(abandoned, "stale", ct);

        var manager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = spoolDir,
                    SpoolBudgetBytes = 64,
                    MaxConcurrentSpools = 1,
                }));
        manager.CleanupAbandonedSpoolFiles().Should().Be(1);
        File.Exists(abandoned).Should().BeFalse();

        Func<Task> nullStreamAct = async () =>
        {
            using var _ = await manager.SpoolAsync(null!, 1, 10, ct);
        };
        await nullStreamAct.Should().ThrowAsync<ArgumentNullException>();

        await using var emptyStream = new MemoryStream();
        Func<Task> negExpectedAct = async () =>
        {
            using var _ = await manager.SpoolAsync(emptyStream, -1, 10, ct);
        };
        await negExpectedAct.Should().ThrowAsync<InvalidDataException>();

        Func<Task> tooLargeExpectedAct = async () =>
        {
            using var _ = await manager.SpoolAsync(emptyStream, 20, 10, ct);
        };
        await tooLargeExpectedAct.Should().ThrowAsync<FileScanPayloadTooLargeException>();

        await using var fourBytes = new MemoryStream([1, 2, 3, 4]);
        using (var lease = await manager.SpoolAsync(fourBytes, expectedLength: null, maximumFileBytes: 100, ct))
        {
            lease.Length.Should().Be(4);
            manager.ActiveSpools.Should().Be(1);
            manager.AvailableSpoolBytes.Should().Be(60);
            manager.HasCapacity(1).Should().BeFalse();

            await using var oneByte = new MemoryStream([1]);
            Func<Task> concurrentBusyAct = async () =>
            {
                using var _ = await manager.SpoolAsync(oneByte, 1, 10, ct);
            };
            await concurrentBusyAct.Should().ThrowAsync<FileScanStagingBusyException>();

            lease.Dispose();
        }

        manager.ActiveSpools.Should().Be(0);
        manager.AvailableSpoolBytes.Should().Be(64);
        manager.HasCapacity(64).Should().BeTrue();
        manager.HasCapacity(65).Should().BeFalse();

        await using var stream65 = new MemoryStream(new byte[65]);
        Func<Task> overBudgetAct = async () =>
        {
            using var _ = await manager.SpoolAsync(stream65, expectedLength: 65, maximumFileBytes: 100, ct);
        };
        await overBudgetAct.Should().ThrowAsync<FileScanStagingBusyException>();

        await using var stream20 = new MemoryStream(new byte[20]);
        Func<Task> streamOverMaxAct = async () =>
        {
            using var _ = await manager.SpoolAsync(stream20, expectedLength: null, maximumFileBytes: 10, ct);
        };
        await streamOverMaxAct.Should().ThrowAsync<FileScanPayloadTooLargeException>();
        manager.ActiveSpools.Should().Be(0);

        await using var stream10 = new MemoryStream(new byte[10]);
        Func<Task> streamOverExpectedAct = async () =>
        {
            using var _ = await manager.SpoolAsync(stream10, expectedLength: 5, maximumFileBytes: 50, ct);
        };
        await streamOverExpectedAct.Should().ThrowAsync<InvalidDataException>();

        await using var stream3 = new MemoryStream(new byte[3]);
        Func<Task> streamUnderExpectedAct = async () =>
        {
            using var _ = await manager.SpoolAsync(stream3, expectedLength: 5, maximumFileBytes: 50, ct);
        };
        await streamUnderExpectedAct.Should().ThrowAsync<InvalidDataException>();
        manager.AvailableSpoolBytes.Should().Be(64);

        var multiManager = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = spoolDir,
                    SpoolBudgetBytes = 32,
                    MaxConcurrentSpools = 2,
                }));
        await using var stream20B = new MemoryStream(new byte[20]);
        using var held = await multiManager.SpoolAsync(stream20B, expectedLength: 20, maximumFileBytes: 32, ct);

        await using var stream5 = new MemoryStream(new byte[5]);
        Func<Task> multiBusyAct = async () =>
        {
            using var _ = await multiManager.SpoolAsync(stream5, expectedLength: null, maximumFileBytes: 100, ct);
        };
        await multiBusyAct.Should().ThrowAsync<FileScanStagingBusyException>();

        await using var stream8 = new MemoryStream(new byte[8]);
        using var second = await multiManager.SpoolAsync(stream8, expectedLength: null, maximumFileBytes: 8, ct);
        second.Length.Should().Be(8);

        // Non-seekable stream with unknown expectedLength exercises dynamic ExpandReservation (both success and budget exhaustion)
        await using (var nonSeekableOk = new NonSeekableMemoryStream(new byte[16]))
        using (var expandedLease = await manager.SpoolAsync(
                   nonSeekableOk,
                   expectedLength: null,
                   maximumFileBytes: 100,
                   ct))
        {
            expandedLease.Length.Should().Be(16);
        }

        await using (var nonSeekableOverBudget = new NonSeekableMemoryStream(new byte[80]))
        {
            Func<Task> expandBusyAct = async () =>
            {
                using var _ = await manager.SpoolAsync(
                    nonSeekableOverBudget,
                    expectedLength: null,
                    maximumFileBytes: 100,
                    ct);
            };
            await expandBusyAct.Should().ThrowAsync<FileScanStagingBusyException>();
        }

        // Best-effort cleanup catch paths on Windows when another handle prevents deletion (benign no-op on POSIX)
        var lockedAbandoned = Path.Combine(spoolDir, "filescan-spool-locked.tmp");
        await File.WriteAllTextAsync(lockedAbandoned, "locked", ct);
        await using (new FileStream(lockedAbandoned, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _ = manager.CleanupAbandonedSpoolFiles();
        }

        if (File.Exists(lockedAbandoned))
        {
            File.Delete(lockedAbandoned);
        }

        await using (var lockPayload = new MemoryStream([1, 2, 3, 4]))
        {
            var leaseToLock = await manager.SpoolAsync(lockPayload, expectedLength: 4, maximumFileBytes: 100, ct);
            var lockedPath = leaseToLock.FilePath;
            await using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                leaseToLock.Dispose();
            }

            if (File.Exists(lockedPath))
            {
                File.Delete(lockedPath);
            }
        }
    }

    [Fact]
    public void PayloadStoreResolver_AndVerdictSinkResolver_CoverAllEdgeCases()
    {
        var storeA = new Mock<IPayloadStore>(MockBehavior.Strict);
        storeA.SetupGet(s => s.StoreName).Returns(" store-a ");
        var storeDup = new Mock<IPayloadStore>(MockBehavior.Strict);
        storeDup.SetupGet(s => s.StoreName).Returns("STORE-A");
        var storeBlank = new Mock<IPayloadStore>(MockBehavior.Strict);
        storeBlank.SetupGet(s => s.StoreName).Returns("  ");

        var readStorageA = new Mock<IReadStorage>(MockBehavior.Strict);
        readStorageA.SetupGet(s => s.StoreName).Returns("store-a");
        var readStorageB = new Mock<IReadStorage>(MockBehavior.Strict);
        readStorageB.SetupGet(s => s.StoreName).Returns("store-b");
        var readStorageBlank = new Mock<IReadStorage>(MockBehavior.Strict);
        readStorageBlank.SetupGet(s => s.StoreName).Returns(" ");

        ((Action)(() => _ = new PayloadStoreResolver(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new PayloadStoreResolver([storeBlank.Object]))).Should().Throw<ArgumentException>();
        ((Action)(() => _ = new PayloadStoreResolver([storeA.Object, storeDup.Object]))).Should()
            .Throw<InvalidOperationException>();
        ((Action)(() => _ = new PayloadStoreResolver([], [readStorageBlank.Object]))).Should()
            .Throw<ArgumentException>();

        var resolver = new PayloadStoreResolver([storeA.Object], [readStorageA.Object, readStorageB.Object]);
        resolver.StoreNames.Should().BeEquivalentTo("store-a", "store-b");
        resolver.TryGetStore(" ", out _).Should().BeFalse();
        resolver.GetRequiredStore("STORE-B").StoreName.Should().Be("store-b");
        ((Action)(() => resolver.GetRequiredStore("missing"))).Should().Throw<FileScanStoreNotFoundException>();
        ((Action)(() => resolver.GetRequiredStore(null!))).Should().Throw<FileScanStoreNotFoundException>();

        var sinkA = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkA.SetupGet(s => s.SinkName).Returns(" sink-a ");
        var sinkDup = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkDup.SetupGet(s => s.SinkName).Returns("SINK-A");
        var sinkBlank = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkBlank.SetupGet(s => s.SinkName).Returns(" ");

        var pubA = new Mock<IMessagePublisher>(MockBehavior.Strict);
        pubA.SetupGet(p => p.PublisherName).Returns("sink-a");
        var pubB = new Mock<IMessagePublisher>(MockBehavior.Strict);
        pubB.SetupGet(p => p.PublisherName).Returns("sink-b");
        var pubBlank = new Mock<IMessagePublisher>(MockBehavior.Strict);
        pubBlank.SetupGet(p => p.PublisherName).Returns(" ");

        ((Action)(() => _ = new VerdictSinkResolver(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new VerdictSinkResolver([sinkBlank.Object]))).Should().Throw<ArgumentException>();
        ((Action)(() => _ = new VerdictSinkResolver([sinkA.Object, sinkDup.Object]))).Should()
            .Throw<InvalidOperationException>();
        ((Action)(() => _ = new VerdictSinkResolver([], options: null, [pubBlank.Object]))).Should()
            .Throw<ArgumentException>();

        var singleResolver = new VerdictSinkResolver([sinkA.Object]);
        singleResolver.GetRequiredSink().Should().BeSameAs(sinkA.Object);

        var multiWithDefault = new VerdictSinkResolver(
            [sinkA.Object],
            Options.Create(
                new WorkerPipelineOptions
                {
                    DefaultVerdictSinkName = " sink-b ",
                }),
            [pubA.Object, pubB.Object]);
        multiWithDefault.SinkNames.Should().BeEquivalentTo("sink-a", "sink-b");
        multiWithDefault.GetRequiredSink().SinkName.Should().Be("sink-b");
        multiWithDefault.GetRequiredSink("SINK-A").Should().BeSameAs(sinkA.Object);

        var multiNoDefault = new VerdictSinkResolver([sinkA.Object], options: null, [pubB.Object]);
        multiNoDefault.TryGetSink(sinkName: null, out _).Should().BeFalse();
        ((Action)(() => multiNoDefault.GetRequiredSink())).Should()
            .Throw<FileScanVerdictSinkNotFoundException>()
            .Which.SinkName.Should()
            .Be("(default)");
        ((Action)(() => multiNoDefault.GetRequiredSink("unknown"))).Should()
            .Throw<FileScanVerdictSinkNotFoundException>()
            .Which.SinkName.Should()
            .Be("unknown");
    }

    [Fact]
    public async Task ServiceCollectionExtensions_RegisterAndResolveAllAbstractionsAsync()
    {
        var services = new ServiceCollection();
        var engine = new Mock<IScanEngine>(MockBehavior.Strict);
        engine.SetupGet(e => e.EngineName).Returns("mock-engine");
        engine.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        services.AddSingleton(engine.Object);

        var readStorage = new Mock<IReadStorage>(MockBehavior.Strict);
        readStorage.SetupGet(s => s.StoreName).Returns("store-1");

        var tagStorage = new Mock<IObjectTagStorage>(MockBehavior.Strict);
        tagStorage.SetupGet(s => s.StoreName).Returns("tag-store");
        services.AddSingleton(tagStorage.Object);

        var msgSource = new Mock<IMessageSource>(MockBehavior.Strict);
        msgSource.SetupGet(s => s.SourceName).Returns("src-1");

        var msgPublisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        msgPublisher.SetupGet(p => p.PublisherName).Returns("pub-1");

        services
            .AddFileScanSpooling(o => o.TempDirectory = _tempRoot)
            .AddFileScanReferenceScanning()
            .AddFileScanWorkerPipeline(o => o.MaxDeliveryCount = 7)
            .AddFileScanMessagingBridge(o => o.DefaultSourceMapping.DefaultStoreName = "store-1")
            .AddMessagingScanJobSource(msgSource.Object)
            .AddMessagingVerdictSink(msgPublisher.Object)
            .AddStoragePayloadStore(readStorage.Object)
            .AddStorageObjectTagPostScanAction(
                tagStorage.Object,
                new StorageObjectTagPostScanActionOptions
                {
                    Enabled = true,
                })
            .AddStorageObjectTagPostScanAction(
                tagStorage.Object,
                new StorageObjectTagPostScanActionOptions
                {
                    Enabled = false,
                })
            .AddStorageObjectTagPostScanActions(
            [
                null!,
                new StorageObjectTagPostScanActionOptions
                {
                    Enabled = false,
                },
                new StorageObjectTagPostScanActionOptions
                {
                    Enabled = true,
                    StoreName = "tag-store",
                    ActionName = "custom-tag",
                },
            ]);

        ((Action)(() => services.AddStorageObjectTagPostScanAction(
                new StorageObjectTagPostScanActionOptions
                {
                    Enabled = true,
                    StoreName = " ",
                })))
            .Should()
            .Throw<ArgumentException>();

        await using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ISpoolCapacityMonitor>().Should().BeSameAs(sp.GetRequiredService<FileScanSpoolManager>());
        sp.GetRequiredService<IReferenceScannerService>().Should().NotBeNull();
        sp.GetRequiredService<IScanJobProcessor>().Should().NotBeNull();
        sp.GetRequiredService<IOptions<WorkerPipelineOptions>>().Value.MaxDeliveryCount.Should().Be(7);

        var bridgeOpts = sp.GetRequiredService<IOptions<FileScanMessagingBridgeOptions>>().Value;
        bridgeOpts.SourceMappings["named"] = new ScanJobSourceMappingOptions
        {
            DefaultStoreName = "named-store",
        };
        bridgeOpts.ResolveMapping(" NAMED ").DefaultStoreName.Should().Be("named-store");
        bridgeOpts.ResolveMapping("unknown").DefaultStoreName.Should().Be("store-1");
        bridgeOpts.ResolveMapping(" ").DefaultStoreName.Should().Be("store-1");

        sp.GetServices<IScanJobSource>().Should().ContainSingle(s => s.SourceName == "src-1");
        sp.GetServices<IVerdictSink>().Should().ContainSingle(s => s.SinkName == "pub-1");
        sp.GetServices<IPayloadStore>().Should().ContainSingle(s => s.StoreName == "store-1");
        sp.GetServices<IPostScanAction>().Should().HaveCount(2);

        var badServices = new ServiceCollection();
        badServices.AddStorageObjectTagPostScanAction(
            new StorageObjectTagPostScanActionOptions
            {
                Enabled = true,
                StoreName = "missing-store",
            });
        await using var badSp = badServices.BuildServiceProvider();
        ((Action)(() => _ = badSp.GetServices<IPostScanAction>().ToList())).Should().Throw<InvalidOperationException>();

        var reg = new ScanEngineRegistration("mock", _ => engine.Object);
        reg.EngineName.Should().Be("mock");
        reg.ResolveEngine(sp).Should().BeSameAs(engine.Object);
    }

    private static ScanEngineResult CreateEngineResult(
        string engineName,
        ScanVerdict verdict,
        long scannedBytes = 0,
        string? rulesVersion = null,
        ScanFailureCode failureCode = ScanFailureCode.None,
        TimeSpan duration = default,
        IReadOnlyList<ScanEngineResult>? subResults = null) =>
        new(
            EngineName: engineName,
            Verdict: verdict,
            ScannedBytes: scannedBytes,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: rulesVersion,
            Findings: [],
            FailureCode: failureCode,
            Duration: duration,
            SubResults: subResults);

    private sealed class NonSeekableMemoryStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
