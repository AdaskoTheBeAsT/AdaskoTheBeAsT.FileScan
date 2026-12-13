using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Worker.Extensions;
using AdaskoTheBeAsT.FileScan.Worker.Hosting;
using AdaskoTheBeAsT.FileScan.Worker.Options;
using AdaskoTheBeAsT.Messaging.Abstractions;
using AdaskoTheBeAsT.YaraX.Interop;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Worker.Test;

public sealed class WorkerCoverageTests
{
    [Fact]
    public void WorkerConsumerHealthState_TracksFailuresAndInFlightCounters()
    {
        var state = new WorkerConsumerHealthState();
        state.InFlightJobs.Should().Be(0);
        state.ProcessedJobs.Should().Be(0);
        state.GetUnhealthySources(3).Should().BeEmpty();

        state.RecordSourceReceiveFailure("sqs-1").Should().Be(1);
        state.RecordSourceReceiveFailure("sqs-1").Should().Be(2);
        state.GetUnhealthySources(3).Should().BeEmpty();
        state.RecordSourceReceiveFailure("SQS-1").Should().Be(3);
        state.GetUnhealthySources(3).Should().ContainSingle().Which.Should().Be("sqs-1");

        // Threshold <= 0 is clamped to 1
        state.RecordSourceReceiveFailure("kafka-1").Should().Be(1);
        state.GetUnhealthySources(0).Should().HaveCount(2);

        state.RecordSourceReceiveSuccess("sqs-1");
        state.GetUnhealthySources(3).Should().BeEmpty();

        state.IncrementInFlight();
        state.IncrementInFlight();
        state.InFlightJobs.Should().Be(2);
        state.DecrementInFlightAndRecordProcessed();
        state.InFlightJobs.Should().Be(1);
        state.ProcessedJobs.Should().Be(1);
    }

    [Fact]
    public async Task WorkerReadinessHealthCheck_CoversHealthyAndAllUnhealthyPathsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        var spoolMock = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMock.SetupGet(m => m.ActiveSpools).Returns(1);
        spoolMock.SetupGet(m => m.AvailableSpoolBytes).Returns(1024);

        var jobSourceMock = new Mock<IScanJobSource>(MockBehavior.Strict);
        jobSourceMock.SetupGet(s => s.SourceName).Returns("source-a ");
        var msgSourceMock = new Mock<IMessageSource>(MockBehavior.Strict);
        msgSourceMock.SetupGet(s => s.SourceName).Returns("SOURCE-A");
        var msgSourceMock2 = new Mock<IMessageSource>(MockBehavior.Strict);
        msgSourceMock2.SetupGet(s => s.SourceName).Returns("source-b");

        var storeMock = new Mock<IPayloadStore>(MockBehavior.Strict);
        var sinkMock = new Mock<IVerdictSink>(MockBehavior.Strict);
        sinkMock.SetupGet(s => s.SinkName).Returns("sink-a");
        var msgPubMock = new Mock<IMessagePublisher>(MockBehavior.Strict);
        msgPubMock.SetupGet(p => p.PublisherName).Returns("sink-b");

        var healthState = new WorkerConsumerHealthState();
        var hostOptions = Microsoft.Extensions.Options.Options.Create(
            new WorkerHostOptions
            {
                RequireJobSourcesForReadiness = false,
                UnhealthyBrokerFailureThreshold = 2,
            });

        // 1. Healthy with deduplicated source/sink counts
        engineMock.Setup(e => e.CheckHealthAsync(ct))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: true, RulesOrDatabaseVersion: "1.0"));

        var check = new WorkerReadinessHealthCheck(
            engineMock.Object,
            [jobSourceMock.Object],
            [storeMock.Object],
            [sinkMock.Object],
            spoolMock.Object,
            healthState,
            hostOptions,
            [msgSourceMock.Object, msgSourceMock2.Object],
            [msgPubMock.Object]);

        var healthy = await check.CheckHealthAsync(new HealthCheckContext(), ct);
        healthy.Status.Should().Be(HealthStatus.Healthy);
        healthy.Data["jobSources"].Should().Be(2);
        healthy.Data["payloadStores"].Should().Be(1);
        healthy.Data["verdictSinks"].Should().Be(2);
        healthy.Data["engineVersions"].Should().Be("1.0");

        // 2. Engine unhealthy (with null RulesOrDatabaseVersion)
        engineMock.Setup(e => e.CheckHealthAsync(ct))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: false, Description: "Rules missing"));
        var engineUnhealthy = await check.CheckHealthAsync(new HealthCheckContext(), ct);
        engineUnhealthy.Status.Should().Be(HealthStatus.Unhealthy);
        engineUnhealthy.Description.Should().Contain("Rules missing");
        engineUnhealthy.Data["engineVersions"].Should().Be(string.Empty);

        // 3. RequireJobSourcesForReadiness = true and 0 sources
        engineMock.Setup(e => e.CheckHealthAsync(ct))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: true));
        var requireCheck = new WorkerReadinessHealthCheck(
            engineMock.Object,
            [],
            [],
            [],
            spoolMock.Object,
            healthState,
            Microsoft.Extensions.Options.Options.Create(
                new WorkerHostOptions
                {
                    RequireJobSourcesForReadiness = true,
                }));
        var noSources = await requireCheck.CheckHealthAsync(new HealthCheckContext(), ct);
        noSources.Status.Should().Be(HealthStatus.Unhealthy);
        noSources.Description.Should().Contain("RequireJobSourcesForReadiness");

        // 4. Broker failure threshold exceeded
        healthState.RecordSourceReceiveFailure("source-b");
        healthState.RecordSourceReceiveFailure("source-b");
        var brokerUnhealthy = await check.CheckHealthAsync(new HealthCheckContext(), ct);
        brokerUnhealthy.Status.Should().Be(HealthStatus.Unhealthy);
        brokerUnhealthy.Data["unhealthySources"].Should().Be("source-b");
    }

    [Fact]
    public void FileScanWorkerConsumerHostedService_StaticHelpersAndGuardClauses()
    {
        var spoolMock = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMock.SetupGet(m => m.MaxConcurrentSpools).Returns(8);
        spoolMock.SetupGet(m => m.SpoolBudgetBytes).Returns(4000);

        FileScanWorkerConsumerHostedService.ComputeEffectiveConcurrency(
                spoolMock.Object,
                new WorkerPipelineOptions
                {
                    MaxConcurrency = 3,
                })
            .Should()
            .Be(3);
        FileScanWorkerConsumerHostedService.ComputeEffectiveConcurrency(
                spoolMock.Object,
                new WorkerPipelineOptions
                {
                    MaxConcurrency = 16,
                })
            .Should()
            .Be(8);
        FileScanWorkerConsumerHostedService.ComputeEffectiveConcurrency(
                spoolMock.Object,
                new WorkerPipelineOptions
                {
                    MaxConcurrency = null,
                })
            .Should()
            .Be(8);

        FileScanWorkerConsumerHostedService.ComputeMinFreeSpoolBytes(
                500,
                spoolMock.Object,
                new WorkerHostOptions
                {
                    MinFreeSpoolBytesToReceive = 250,
                })
            .Should()
            .Be(250);
        FileScanWorkerConsumerHostedService.ComputeMinFreeSpoolBytes(
                500,
                spoolMock.Object,
                new WorkerHostOptions
                {
                    MinFreeSpoolBytesToReceive = 0,
                })
            .Should()
            .Be(500);
        FileScanWorkerConsumerHostedService.ComputeMinFreeSpoolBytes(
                5000,
                spoolMock.Object,
                new WorkerHostOptions
                {
                    MinFreeSpoolBytesToReceive = 0,
                })
            .Should()
            .Be(1000);

        var processorMock = new Mock<IScanJobProcessor>(MockBehavior.Strict);
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(500);
        var healthState = new WorkerConsumerHealthState();
        var pipeOpts = Microsoft.Extensions.Options.Options.Create(new WorkerPipelineOptions());
        var hostOpts = Microsoft.Extensions.Options.Options.Create(new WorkerHostOptions());
        var logger = NullLogger<FileScanWorkerConsumerHostedService>.Instance;

        var nullSources = () => new FileScanWorkerConsumerHostedService(
            null!,
            processorMock.Object,
            engineMock.Object,
            spoolMock.Object,
            healthState,
            pipeOpts,
            hostOpts,
            logger);
        nullSources.Should().Throw<ArgumentNullException>();

        // Verify IMessageSource deduplication with existing IScanJobSource
        var existingSrc = new Mock<IScanJobSource>(MockBehavior.Strict);
        existingSrc.SetupGet(s => s.SourceName).Returns("dup");
        var dupMsgSrc = new Mock<IMessageSource>(MockBehavior.Strict);
        dupMsgSrc.SetupGet(s => s.SourceName).Returns(" DUP ");
        var newMsgSrc = new Mock<IMessageSource>(MockBehavior.Strict);
        newMsgSrc.SetupGet(s => s.SourceName).Returns("fresh-msg");

        using var svc = new FileScanWorkerConsumerHostedService(
            [existingSrc.Object],
            processorMock.Object,
            engineMock.Object,
            spoolMock.Object,
            healthState,
            pipeOpts,
            hostOpts,
            logger,
            [dupMsgSrc.Object, newMsgSrc.Object],
            Microsoft.Extensions.Options.Options.Create(new FileScanMessagingBridgeOptions()));
        svc.EffectiveConcurrency.Should().Be(8);
        svc.MinFreeSpoolBytes.Should().Be(500);
    }

    [Fact]
    public async Task FileScanWorkerConsumerHostedService_IdleZeroSourcesExitsImmediatelyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var processorMock = new Mock<IScanJobProcessor>(MockBehavior.Strict);
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1000);
        var spoolMock = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMock.SetupGet(m => m.MaxConcurrentSpools).Returns(2);
        spoolMock.SetupGet(m => m.SpoolBudgetBytes).Returns(4096);

        using var svc = new FileScanWorkerConsumerHostedService(
            [],
            processorMock.Object,
            engineMock.Object,
            spoolMock.Object,
            new WorkerConsumerHealthState(),
            Microsoft.Extensions.Options.Options.Create(new WorkerPipelineOptions()),
            Microsoft.Extensions.Options.Options.Create(new WorkerHostOptions()),
            NullLogger<FileScanWorkerConsumerHostedService>.Instance);

        await svc.StartAsync(ct);
        if (svc.ExecuteTask is not null)
        {
            await svc.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        await svc.StopAsync(ct);
        svc.EffectiveConcurrency.Should().Be(2);
    }

    [Fact]
    public async Task FileScanWorkerConsumerHostedService_ProcessesRetriesBackoffsCapacityAndShutdownAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1000);

        var spoolAvailable = false;
        var activeSpools = 2;
        var spoolMock = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMock.SetupGet(m => m.MaxConcurrentSpools).Returns(2);
        spoolMock.SetupGet(m => m.SpoolBudgetBytes).Returns(4096);
        spoolMock.SetupGet(m => m.ActiveSpools).Returns(() => activeSpools);
        spoolMock.Setup(m => m.HasCapacity(It.IsAny<long>())).Returns(() => spoolAvailable);

        var receiveCall = 0;
        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var okLease = CreateMockLease("ok-1", disposeThrows: false);
        var errLease = CreateMockLease("err-2", disposeThrows: true);
        var cancelLease = CreateMockLease("cancel-3", disposeThrows: false);

        var sourceMock = new Mock<IScanJobSource>(MockBehavior.Strict);
        sourceMock.SetupGet(s => s.SourceName).Returns("primary");
        sourceMock.Setup(s => s.ReceiveAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((
                int _,
                TimeSpan _,
                CancellationToken token) =>
            {
                var step = Interlocked.Increment(ref receiveCall);
                if (step == 1)
                {
                    return Task.FromException<IReadOnlyList<IScanJobLease>>(
                        new InvalidOperationException("transient broker failure"));
                }

                if (step == 2)
                {
                    return Task.FromResult<IReadOnlyList<IScanJobLease>>([]);
                }

                if (step == 3)
                {
                    return Task.FromResult<IReadOnlyList<IScanJobLease>>([okLease.Object, errLease.Object]);
                }

                if (step == 4)
                {
                    return Task.FromResult<IReadOnlyList<IScanJobLease>>([cancelLease.Object]);
                }

                allDone.TrySetResult();
                return WaitUntilCanceledAsync(token);
            });

        var processorMock = new Mock<IScanJobProcessor>(MockBehavior.Strict);
        processorMock.Setup(p => p.ProcessAsync(It.IsAny<IScanJobLease>(), It.IsAny<CancellationToken>()))
            .Returns((
                IScanJobLease lease,
                CancellationToken token) =>
            {
                if (string.Equals(lease.DeliveryId, "err-2", StringComparison.Ordinal))
                {
                    return Task.FromException<JobProcessingOutcome>(
                        new InvalidOperationException("unhandled processing error"));
                }

                if (string.Equals(lease.DeliveryId, "cancel-3", StringComparison.Ordinal))
                {
                    return WaitForShutdownCancelAsync(token);
                }

                return Task.FromResult(JobProcessingOutcome.CompletedClean);
            });

        var healthState = new WorkerConsumerHealthState();
        using var svc = new FileScanWorkerConsumerHostedService(
            [sourceMock.Object],
            processorMock.Object,
            engineMock.Object,
            spoolMock.Object,
            healthState,
            Microsoft.Extensions.Options.Options.Create(
                new WorkerPipelineOptions
                {
                    MaxConcurrency = 2,
                    ReceiveBatchSize = 2,
                    ReceiveWaitTime = TimeSpan.FromMilliseconds(50),
                    IdleBackoffDelay = TimeSpan.FromMilliseconds(5),
                    CapacityBackoffDelay = TimeSpan.FromMilliseconds(10),
                }),
            Microsoft.Extensions.Options.Options.Create(
                new WorkerHostOptions
                {
                    InitialErrorBackoff = TimeSpan.FromMilliseconds(10),
                    MaxErrorBackoff = TimeSpan.FromMilliseconds(200),
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(5),
                }),
            NullLogger<FileScanWorkerConsumerHostedService>.Instance);

        await svc.StartAsync(ct);

        // Exercise availableSpoolSlots <= 0, then HasCapacity == false, then open capacity
        await Task.Delay(25, ct);
        activeSpools = 0;
        await Task.Delay(25, ct);
        spoolAvailable = true;

        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Stopping cancels WaitUntilCanceledAsync and WaitForShutdownCancelAsync
        await svc.StopAsync(ct);

        healthState.ProcessedJobs.Should().Be(3);
        healthState.InFlightJobs.Should().Be(0);
    }

    [Fact]
    public async Task FileScanWorkerConsumerHostedService_AbandonsRemainingLeasesAndDrainTimeoutAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1000);

        var spoolMock = new Mock<ISpoolCapacityMonitor>(MockBehavior.Strict);
        spoolMock.SetupGet(m => m.MaxConcurrentSpools).Returns(1);
        spoolMock.SetupGet(m => m.SpoolBudgetBytes).Returns(4096);
        spoolMock.SetupGet(m => m.ActiveSpools).Returns(0);
        spoolMock.Setup(m => m.HasCapacity(It.IsAny<long>())).Returns(value: true);

        var firstJobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstJob =
            new TaskCompletionSource<JobProcessingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var lease0 = CreateMockLease("busy-0", disposeThrows: false, abandonThrows: false);
        var lease1 = CreateMockLease("stuck-1", disposeThrows: false, abandonThrows: false);
        var lease2 = CreateMockLease("abandon-ok-2", disposeThrows: false, abandonThrows: false);
        var lease3 = CreateMockLease("abandon-fail-3", disposeThrows: true, abandonThrows: true);
        var releaseZeroJob =
            new TaskCompletionSource<JobProcessingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var received = 0;
        var sourceMock = new Mock<IScanJobSource>(MockBehavior.Strict);
        sourceMock.SetupGet(s => s.SourceName).Returns("batch-src");
        sourceMock.Setup(s => s.ReceiveAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((
                int _,
                TimeSpan _,
                CancellationToken token) =>
            {
                var n = Interlocked.Increment(ref received);
                if (n == 1)
                {
                    // Single lease occupies the concurrency=1 gate so the loop immediately hits ComputeReceiveLimit -> availableConcurrency <= 0
                    return Task.FromResult<IReadOnlyList<IScanJobLease>>([lease0.Object]);
                }

                if (n == 2)
                {
                    // Return 3 leases while concurrency == 1: lease1 occupies gate, lease2+3 wait on gate until shutdown cancels it!
                    return Task.FromResult<IReadOnlyList<IScanJobLease>>([lease1.Object, lease2.Object, lease3.Object]);
                }

                return WaitUntilCanceledAsync(token);
            });

        var processorMock = new Mock<IScanJobProcessor>(MockBehavior.Strict);
        processorMock.Setup(p => p.ProcessAsync(It.IsAny<IScanJobLease>(), It.IsAny<CancellationToken>()))
            .Returns((
                IScanJobLease lease,
                CancellationToken _) =>
            {
                if (string.Equals(lease.DeliveryId, "busy-0", StringComparison.Ordinal))
                {
#pragma warning disable VSTHRD003 // Intentional test synchronization gate.
                    return releaseZeroJob.Task;
#pragma warning restore VSTHRD003
                }

                firstJobStarted.TrySetResult();
#pragma warning disable VSTHRD003 // Intentional test synchronization gate.
                return releaseFirstJob.Task;
#pragma warning restore VSTHRD003
            });

        using var svc = new FileScanWorkerConsumerHostedService(
            [sourceMock.Object],
            processorMock.Object,
            engineMock.Object,
            spoolMock.Object,
            new WorkerConsumerHealthState(),
            Microsoft.Extensions.Options.Options.Create(
                new WorkerPipelineOptions
                {
                    MaxConcurrency = 1,
                    ReceiveBatchSize = 3,
                    IdleBackoffDelay = TimeSpan.Zero,
                    CapacityBackoffDelay = TimeSpan.Zero,
                }),
            Microsoft.Extensions.Options.Options.Create(
                new WorkerHostOptions
                {
                    ShutdownDrainTimeout = TimeSpan.FromMilliseconds(50),
                }),
            NullLogger<FileScanWorkerConsumerHostedService>.Instance);

        await svc.StartAsync(ct);

        // Let lease0 occupy concurrency=1 while the loop checks ComputeReceiveLimit() == 0, then release lease0
        await Task.Delay(30, ct);
        releaseZeroJob.TrySetResult(JobProcessingOutcome.CompletedClean);
        await firstJobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Give DispatchLeasesAsync a moment to block on _concurrencyGate.WaitAsync for lease2
        await Task.Delay(50, ct);

        // Stop triggers cancellation -> abandons lease2 & lease3, then DrainInFlightJobsAsync times out on stuck lease1
        await svc.StopAsync(ct);

        lease2.Verify(l => l.AbandonAsync(TimeSpan.Zero, "Worker shutting down", CancellationToken.None), Times.Once);
        lease3.Verify(l => l.AbandonAsync(TimeSpan.Zero, "Worker shutting down", CancellationToken.None), Times.Once);

        releaseFirstJob.TrySetResult(JobProcessingOutcome.CompletedClean);
        await Task.Delay(30, ct);
    }

    [Fact]
    public void WorkerHostingExtensions_ResolveAndRegisterEnginesAndCloudProviders()
    {
        // Null guards
        Action nullEngineBuilder = () => ((WebApplicationBuilder)null!).AddConfiguredScanEngines();
        nullEngineBuilder.Should().Throw<ArgumentNullException>();
        Action nullCloudServices = () =>
            ((IServiceCollection)null!).AddConfiguredCloudProviders(new ConfigurationBuilder().Build());
        nullCloudServices.Should().Throw<ArgumentNullException>();
        Action nullCloudConfig = () => new ServiceCollection().AddConfiguredCloudProviders(null!);
        nullCloudConfig.Should().Throw<ArgumentNullException>();
        Action nullOtelBuilder = () => ((WebApplicationBuilder)null!).AddOptionalFileScanOpenTelemetry();
        nullOtelBuilder.Should().Throw<ArgumentNullException>();
        Action nullProbesApp = () => ((WebApplication)null!).MapWorkerHealthProbes();
        nullProbesApp.Should().Throw<ArgumentNullException>();

        // Default auto-selection -> yarax
        var defaultConfig = new ConfigurationBuilder().Build();
        WorkerHostingExtensions.ResolveEnabledEngines(defaultConfig).Should().Contain("yarax");

        // Explicit list with whitespace and casing
        var explicitConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanEngines:Enabled:0"] = " ClamAV ",
                    ["FileScanEngines:Enabled:1"] = "   ",
                    ["FileScanEngines:Enabled:2"] = "YaraX-Remote",
                })
            .Build();
        WorkerHostingExtensions.ResolveEnabledEngines(explicitConfig)
            .Should()
            .BeEquivalentTo("clamav", "yarax-remote");

        // No matching engine -> throws InvalidOperationException
        var badBuilder = WebApplication.CreateBuilder();
        badBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["FileScanEngines:Enabled:0"] = "does-not-exist",
            });
        Action noEngines = () => badBuilder.AddConfiguredScanEngines();
        noEngines.Should().Throw<InvalidOperationException>();

        // Multi-engine (yarax-remote + clamav) registers CompositeScanEngine
        var multiBuilder = WebApplication.CreateBuilder();
        multiBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["FileScanEngines:Enabled:0"] = "yarax-remote",
                ["FileScanEngines:Enabled:1"] = "clamav",
                ["FileScan:Engines:YaraXRemote:Endpoint"] = "http://127.0.0.1:5001",
            });
        multiBuilder.AddConfiguredScanEngines();
        multiBuilder.Services.Should().Contain(d => d.ServiceType == typeof(IScanEngine));

        // In-process YaraX engine + YaraForge resilient HttpClient (EnforceOutboundUrlValidation = true and false)
        foreach (var enforceValidation in new[]
                 {
                     true,
                     false,
                 })
        {
            var yaraBuilder = WebApplication.CreateBuilder();
            yaraBuilder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanEngines:Enabled:0"] = "yarax",
                    ["YaraXConfiguration:AllowEmptyRules"] = "true",
                    ["YaraXConfiguration:YaraForge:EnforceOutboundUrlValidation"] =
                        enforceValidation ? "true" : "false",
                    ["YaraXConfiguration:YaraForge:HttpTimeout"] = "00:00:30",
                });
            yaraBuilder.AddConfiguredScanEngines();
            using var sp = yaraBuilder.Services.BuildServiceProvider();
            var syncService = sp.GetRequiredService<IYaraForgeRuleSyncService>();
            syncService.Should().NotBeNull();
        }

        // Cloud providers + StorageTagActions
        var cloudServices = new ServiceCollection();
        cloudServices.AddLogging();
        var cloudConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScan:StorageTagActions:0:Enabled"] = "true",
                    ["FileScan:StorageTagActions:0:StoreName"] = "local",
                })
            .Build();
        cloudServices.AddConfiguredCloudProviders(cloudConfig);
        cloudServices.Should().Contain(d => d.ServiceType == typeof(IPostScanAction));
    }

    [Fact]
    public async Task WorkerHostingExtensions_OpenTelemetryCoversAllBranchesAsync()
    {
        var logger = NullLogger.Instance;

        // Exercise protected Program constructor
        DerivedWorkerProgram.Create().Should().NotBeNull();

        // 1. Disabled by default when OpenTelemetry is not enabled
        var disabledBuilder = WebApplication.CreateBuilder();
        var disabledInfo = disabledBuilder.AddOptionalFileScanOpenTelemetry();
        disabledInfo.Enabled.Should().BeFalse();
        disabledInfo.LogIfEnabled(logger);

        // 2. Enabled with OTLP grpc + tracing + metrics + logging + process instrumentation + Azure Monitor (and idempotent second call)
        var fullBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
            });
        fullBuilder.Configuration.Sources.Clear();
        fullBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:ServiceName"] = " ",
                ["OpenTelemetry:ServiceNamespace"] = " ",
                ["OpenTelemetry:OtlpEndpoint"] = "http://localhost:4317",
                ["OpenTelemetry:OtlpProtocol"] = "grpc",
                ["OpenTelemetry:AzureMonitorConnectionString"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://westus2-0.in.applicationinsights.azure.com/",
                ["OpenTelemetry:EnableTracing"] = "true",
                ["OpenTelemetry:EnableMetrics"] = "true",
                ["OpenTelemetry:EnableLogging"] = "true",
                ["OpenTelemetry:EnableLiveMetrics"] = "false",
                ["OpenTelemetry:EnableHttpClientInstrumentation"] = "true",
                ["OpenTelemetry:EnableRuntimeInstrumentation"] = "true",
                ["OpenTelemetry:EnableProcessInstrumentation"] = "true",
            });
        var fullInfo = fullBuilder.AddOptionalFileScanOpenTelemetry();
        fullInfo.Enabled.Should().BeTrue();
        fullInfo.OtlpEnabled.Should().BeTrue();
        fullInfo.AzureMonitorEnabled.Should().BeTrue();
        fullInfo.LogIfEnabled(logger);

        // Second registration hits AzureMonitorRegisteredMarker idempotency branch
        var secondInfo = fullBuilder.AddOptionalFileScanOpenTelemetry();
        secondInfo.AzureMonitorEnabled.Should().BeTrue();

        await using (var fullApp = fullBuilder.Build())
        {
            fullApp.Services.GetRequiredService<WorkerHostingExtensions.AzureMonitorRegisteredMarker>()
                .IsRegistered.Should()
                .BeTrue();
            fullApp.Services.GetService<TracerProvider>().Should().NotBeNull();
            fullApp.Services.GetService<MeterProvider>().Should().NotBeNull();
            fullApp.Services.GetRequiredService<ILoggerFactory>().CreateLogger("test").LogInformation("otel test");
        }

        // 3. Enabled via env fallback + http/protobuf + explicit SamplingRatio + custom ServiceName/ServiceNamespace
        var fallbackBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
            });
        fallbackBuilder.Configuration.Sources.Clear();
        fallbackBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4318",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["OpenTelemetry:ServiceName"] = "custom-worker",
                ["OpenTelemetry:ServiceNamespace"] = "custom-ns",
                ["OpenTelemetry:SamplingRatio"] = "0.5",
                ["OpenTelemetry:EnableTracing"] = "true",
                ["OpenTelemetry:EnableMetrics"] = "false",
                ["OpenTelemetry:EnableLogging"] = "false",
            });
        var fallbackInfo = fallbackBuilder.AddOptionalFileScanOpenTelemetry();
        fallbackInfo.Enabled.Should().BeTrue();
        fallbackInfo.OtlpEnabled.Should().BeTrue();
        fallbackInfo.AzureMonitorEnabled.Should().BeFalse();
        await using (var fallbackApp = fallbackBuilder.Build())
        {
            fallbackApp.Services.GetService<TracerProvider>().Should().NotBeNull();
        }

        // 4. Blank protocol + Production default sampling (no SamplingRatio key) + Tracing/Metrics without OtlpEndpoint
        var noEndpointBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
            });
        noEndpointBuilder.Configuration.Sources.Clear();
        noEndpointBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:OtlpProtocol"] = string.Empty,
                ["OpenTelemetry:EnableHttpClientInstrumentation"] = "false",
                ["OpenTelemetry:EnableRuntimeInstrumentation"] = "false",
            });
        var noEndpointInfo = noEndpointBuilder.AddOptionalFileScanOpenTelemetry();
        noEndpointInfo.Enabled.Should().BeTrue();
        noEndpointInfo.OtlpEnabled.Should().BeFalse();

        // 5. Unknown protocol + non-URI OTLP endpoint + disabled tracing/metrics/logging
        var unknownProtoBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
            });
        unknownProtoBuilder.Configuration.Sources.Clear();
        unknownProtoBuilder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:OtlpEndpoint"] = "not-a-valid-uri",
                ["OpenTelemetry:OtlpProtocol"] = "unknown-proto",
                ["OpenTelemetry:EnableTracing"] = "false",
                ["OpenTelemetry:EnableMetrics"] = "false",
                ["OpenTelemetry:EnableLogging"] = "false",
            });
        unknownProtoBuilder.AddOptionalFileScanOpenTelemetry().Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task WorkerProgram_ServesHealthLiveAndHealthReadyAndLogsDeprecatedConfigAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.EngineName).Returns("mock-engine");
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1024 * 1024);
        engineMock.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("mock-engine", IsHealthy: true, RulesOrDatabaseVersion: "2.0"));

        await using var factory = new TestWorkerFactory(engineMock.Object, includeDeprecatedSection: true);
        using var client = factory.CreateClient();

        using var liveResponse = await client.GetAsync(new Uri("/health/live", UriKind.Relative), ct);
        liveResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        liveResponse.Headers.CacheControl.Should().NotBeNull();
        liveResponse.Headers.CacheControl.NoStore.Should().BeTrue();
        var liveBody = await liveResponse.Content.ReadAsStringAsync(ct);
        using (var liveJson = JsonDocument.Parse(liveBody))
        {
            liveJson.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
        }

        using var readyResponse = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), ct);
        readyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var readyBody = await readyResponse.Content.ReadAsStringAsync(ct);
        using (var readyJson = JsonDocument.Parse(readyBody))
        {
            readyJson.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
            readyJson.RootElement.GetProperty("checks")
                .GetProperty("filescan_worker")
                .GetProperty("status")
                .GetString()
                .Should()
                .Be("Healthy");
        }
    }

    private static Mock<IScanJobLease> CreateMockLease(
        string deliveryId,
        bool disposeThrows,
        bool abandonThrows = false)
    {
        var lease = new Mock<IScanJobLease>(MockBehavior.Strict);
        lease.SetupGet(l => l.DeliveryId).Returns(deliveryId);

        if (abandonThrows)
        {
            lease.Setup(l => l.AbandonAsync(It.IsAny<TimeSpan>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("abandon failed"));
        }
        else
        {
            lease.Setup(l => l.AbandonAsync(It.IsAny<TimeSpan>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        }

        if (disposeThrows)
        {
            lease.Setup(l => l.DisposeAsync())
                .ThrowsAsync(new InvalidOperationException("dispose failed"));
        }
        else
        {
            lease.Setup(l => l.DisposeAsync())
                .Returns(ValueTask.CompletedTask);
        }

        return lease;
    }

    private static async Task<IReadOnlyList<IScanJobLease>> WaitUntilCanceledAsync(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return [];
    }

    private static async Task<JobProcessingOutcome> WaitForShutdownCancelAsync(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return JobProcessingOutcome.CompletedClean;
    }

    private sealed class DerivedWorkerProgram : Program
    {
        public static DerivedWorkerProgram Create() => new();
    }

    private sealed class TestWorkerFactory(
        IScanEngine scanEngine,
        bool includeDeprecatedSection)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((
                _,
                config) =>
            {
                var overrides = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanEngines:Enabled:0"] = "yarax-remote",
                    ["FileScan:Engines:YaraXRemote:Endpoint"] = "http://127.0.0.1:5001",
                    ["OpenTelemetry:Enabled"] = "false",
                };
                if (includeDeprecatedSection)
                {
                    overrides["FileScanPayloadStores:FileSystem:Placeholder"] = "legacy";
                }

                config.AddInMemoryCollection(overrides);
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IScanEngine>();
                services.AddSingleton(scanEngine);
            });
        }
    }
}
