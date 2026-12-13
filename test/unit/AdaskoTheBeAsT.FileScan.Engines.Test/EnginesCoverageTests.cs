using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.ClamAV.Client;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Engine.ClamAV;
using AdaskoTheBeAsT.FileScan.Engine.YaraX;
using AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;
using AdaskoTheBeAsT.YaraX.Client.Grpc;
using AdaskoTheBeAsT.YaraX.Client.Http;
using AdaskoTheBeAsT.YaraX.Contracts;
using AdaskoTheBeAsT.YaraX.Interop;
using AwesomeAssertions;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

#pragma warning disable SCS0018, SEC0112, SEC0116 // Unit tests manage isolated temp directories under Path.GetTempPath().

namespace AdaskoTheBeAsT.FileScan.Engines.Test;

public sealed class EnginesCoverageTests : IDisposable
{
    private readonly string _tempRoot;

    public EnginesCoverageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filescan-eng-cov-{Guid.NewGuid():N}");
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
    public async Task ClamAvScanEngine_CoversAllMappingLocalMountTimeoutsAndHealthErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var mountDir = Path.Combine(_tempRoot, "clam-mount");
        Directory.CreateDirectory(mountDir);
        var insideFile = Path.Combine(mountDir, "sub", "sample.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(insideFile)!);
        await File.WriteAllBytesAsync(insideFile, [1, 2, 3, 4], ct);
        var outsideFile = Path.Combine(_tempRoot, "outside.bin");
        await File.WriteAllBytesAsync(outsideFile, [5, 6, 7, 8], ct);

        var client = new Mock<IClamAvClient>(MockBehavior.Strict);
        client.SetupGet(c => c.MaximumFileBytes).Returns(100);

        // Engine options with blank EngineName and client LocalMount enabled
        var clientOpts = Options.Create(
            new ClamAvClientOptions
            {
                LocalMount = new ClamAvLocalMountOptions
                {
                    Enabled = true,
                    LocalRootDirectory = mountDir + Path.DirectorySeparatorChar,
                },
            });
        var sut = new ClamAvScanEngine(
            client.Object,
            Options.Create(
                new ClamAvEngineOptions
                {
                    EngineName = "  ",
                }),
            clientOpts);
        sut.EngineName.Should().Be(ClamAvEngineOptions.DefaultEngineName);
        sut.SupportsTrustedLocalFilePath.Should().BeTrue();
        sut.MaximumFileBytes.Should().Be(100);

        // Explicit LocalMountRootDirectory without trailing separator
        var sutExplicitMount = new ClamAvScanEngine(
            client.Object,
            Options.Create(
                new ClamAvEngineOptions
                {
                    EngineName = " clam-custom ",
                    LocalMountRootDirectory = mountDir,
                }));
        sutExplicitMount.EngineName.Should().Be("clam-custom");
        sutExplicitMount.SupportsTrustedLocalFilePath.Should().BeTrue();

        // CheckHealthAsync exception -> unhealthy; caller cancellation -> rethrown
        client.Setup(c => c.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("socket refused"));
        var unhealthy = await sut.CheckHealthAsync(ct);
        unhealthy.IsHealthy.Should().BeFalse();
        unhealthy.Description.Should().Contain("socket refused");

        using (var cancelledCts = new CancellationTokenSource())
        {
            await cancelledCts.CancelAsync();
            client.Setup(c => c.CheckHealthAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cancelledCts.Token));
            Func<Task<ScanEngineHealth>> healthCancelAct = async () => await sut.CheckHealthAsync(cancelledCts.Token);
            await healthCancelAct.Should().ThrowAsync<OperationCanceledException>();
        }

        // ScanLocalFileAsync validation errors
        (await sut.ScanLocalFileAsync(insideFile, -1, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);
        (await sut.ScanLocalFileAsync(insideFile, 101, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadTooLarge);

        // ScanLocalFileAsync inside mount uses zSCAN (ScanLocalFileAsync on IClamAvClient)
        var expectedRel = Path.Combine("sub", "sample.bin");
        client.Setup(c => c.ScanLocalFileAsync(expectedRel, 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ClamAvScanResult
                {
                    Verdict = ClamAvScanVerdict.Infected,
                    RawResponse = "FOUND",
                    ScannedBytes = 4,
                    Findings =
                    [
                        new ClamAvScanFinding
                        {
                            SignatureName = "Heur.Test",
                            Category = "Heur",
                            IsHeuristic = true,
                        },
                    ],
                    FailureCode = ClamAvFailureCode.None,
                });
        var mountRes = await sut.ScanLocalFileAsync(insideFile, 4, cancellationToken: ct);
        mountRes.Verdict.Should().Be(ScanVerdict.Infected);
        mountRes.Findings.Should().ContainSingle().Which.Tags.Should().Contain("heuristic");

        // ScanLocalFileAsync inside mount timeout
        client.Setup(c => c.ScanLocalFileAsync(expectedRel, 4, It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                long _,
                CancellationToken token) => DelayClamAvAsync(token));
        var mountTimeout = await sut.ScanLocalFileAsync(
            insideFile,
            4,
            new ScanEngineOptions
            {
                TimeoutSeconds = 1,
            },
            ct);
        mountTimeout.FailureCode.Should().Be(ScanFailureCode.ScanTimeout);

        // ScanLocalFileAsync outside mount streams file via ScanStreamAsync
        client.Setup(c => c.ScanStreamAsync(It.IsAny<Stream>(), 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ClamAvScanResult
                {
                    Verdict = ClamAvScanVerdict.Clean,
                    RawResponse = "OK",
                    ScannedBytes = 4,
                    FailureCode = ClamAvFailureCode.None,
                });
        (await sut.ScanLocalFileAsync(outsideFile, 4, cancellationToken: ct)).Verdict.Should().Be(ScanVerdict.Clean);

        // ScanLocalFileAsync outside mount missing file & missing directory -> PayloadNotFound
        (await sut.ScanLocalFileAsync(Path.Combine(_tempRoot, "missing.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);
        (await sut.ScanLocalFileAsync(Path.Combine(_tempRoot, "no-dir", "missing.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);

        // Non-qualified path throws ArgumentException
        var sutNoMount = new ClamAvScanEngine(client.Object);
        var relPathAct = () => sutNoMount.ScanLocalFileAsync("relative/path.bin", 4, cancellationToken: ct);
        await relPathAct.Should().ThrowAsync<ArgumentException>();

        // ScanStreamAsync timeout
        client.Setup(c => c.ScanStreamAsync(It.IsAny<Stream>(), 4, It.IsAny<CancellationToken>()))
            .Returns((
                Stream _,
                long? _,
                CancellationToken token) => DelayClamAvAsync(token));
        await using var ms = new MemoryStream([1, 2, 3, 4]);
        var streamTimeout = await sutNoMount.ScanStreamAsync(
            ms,
            4,
            new ScanEngineOptions
            {
                TimeoutSeconds = 1,
            },
            ct);
        streamTimeout.FailureCode.Should().Be(ScanFailureCode.ScanTimeout);

        // Map all ClamAvScanVerdict and ClamAvFailureCode enum cases
        foreach (var (clamVerdict, expectedVerdict) in new[]
                 {
                     (ClamAvScanVerdict.Clean, ScanVerdict.Clean),
                     (ClamAvScanVerdict.Infected, ScanVerdict.Infected),
                     (ClamAvScanVerdict.Incomplete, ScanVerdict.Incomplete),
                     (ClamAvScanVerdict.Failed, ScanVerdict.Failed),
                 })
        {
            foreach (var (clamCode, expectedCode) in new[]
                     {
                         (ClamAvFailureCode.None, ScanFailureCode.None),
                         (ClamAvFailureCode.PayloadTooLarge, ScanFailureCode.PayloadTooLarge),
                         (ClamAvFailureCode.HeuristicsLimitsExceeded, ScanFailureCode.HeuristicsLimitsExceeded),
                         (ClamAvFailureCode.EncryptedContent, ScanFailureCode.EncryptedContent),
                         (ClamAvFailureCode.LengthMismatch, ScanFailureCode.LengthMismatch),
                         (ClamAvFailureCode.InvalidPath, ScanFailureCode.InvalidObjectKey),
                         (ClamAvFailureCode.FileNotFound, ScanFailureCode.PayloadNotFound),
                         (ClamAvFailureCode.ScanTimeout, ScanFailureCode.ScanTimeout),
                         (ClamAvFailureCode.DaemonUnavailable, ScanFailureCode.EngineUnavailable),
                         (ClamAvFailureCode.ProtocolError, ScanFailureCode.ProtocolError),
                         (ClamAvFailureCode.AuthenticationFailed, ScanFailureCode.AuthenticationFailed),
                         ((ClamAvFailureCode)999, ScanFailureCode.ScanError),
                     })
            {
                client.Setup(c => c.ScanStreamAsync(It.IsAny<Stream>(), 1, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(
                        new ClamAvScanResult
                        {
                            Verdict = clamVerdict,
                            RawResponse = "R",
                            ScannedBytes = 1,
                            FailureCode = clamCode,
                        });
                await using var one = new MemoryStream([1]);
                var mapped = await sutNoMount.ScanStreamAsync(one, 1, cancellationToken: ct);
                mapped.Verdict.Should().Be(expectedVerdict);
                mapped.FailureCode.Should().Be(expectedCode);
            }
        }
    }

    [Fact]
    public async Task ClamAvServiceCollectionExtensions_RegisterViaActionAndConfigurationAsync()
    {
        var services1 = new ServiceCollection();
        services1.AddFileScanClamAvEngine(
            c => c.Host = "127.0.0.1",
            e => e.EngineName = "clam-a");
        await using (var sp1 = services1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IScanEngine>().EngineName.Should().Be("clam-a");
            sp1.GetServices<ScanEngineRegistration>().Should().ContainSingle(r => r.EngineName == "clamav");
        }

        var services2 = new ServiceCollection();
        services2.AddFileScanClamAvEngine(c => c.Host = "127.0.0.1");
        await using (var sp2 = services2.BuildServiceProvider())
        {
            sp2.GetRequiredService<IScanEngine>().EngineName.Should().Be("clamav");
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ClamAv:Host"] = "127.0.0.1",
                    ["FileScan:Engines:ClamAv:EngineName"] = "clam-cfg",
                })
            .Build();
        var services3 = new ServiceCollection();
        services3.AddFileScanClamAvEngine(config);
        await using var sp3 = services3.BuildServiceProvider();
        sp3.GetRequiredService<IScanEngine>().EngineName.Should().Be("clam-cfg");
    }

    [Fact]
    public async Task YaraXScanEngine_CoversAllExceptionsMetadataTypesLocalFileAndSpoolAdapterAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var yara = new Mock<IYaraXScannerService>(MockBehavior.Strict);
        yara.SetupGet(s => s.MaximumFileBytes).Returns(100);
        yara.Setup(s => s.GetRulesStatus()).Throws(new InvalidOperationException("rules unavailable"));

        var sut = new YaraXScanEngine(
            yara.Object,
            Options.Create(
                new YaraXEngineOptions
                {
                    EngineName = " ",
                }));
        sut.EngineName.Should().Be(YaraXEngineOptions.DefaultEngineName);

        // Unhealthy check + TryGetRulesVersion swallows error
        var unhealthy = await sut.CheckHealthAsync(ct);
        unhealthy.IsHealthy.Should().BeFalse();
        unhealthy.Description.Should().Contain("rules unavailable");

        // Validation errors on ScanStreamAsync and ScanLocalFileAsync
        await using (var empty = new MemoryStream())
        {
            (await sut.ScanStreamAsync(empty, -1, cancellationToken: ct)).FailureCode.Should()
                .Be(ScanFailureCode.LengthMismatch);
            (await sut.ScanStreamAsync(empty, 101, cancellationToken: ct)).FailureCode.Should()
                .Be(ScanFailureCode.PayloadTooLarge);
            (await sut.ScanLocalFileAsync("/tmp/a.bin", -1, cancellationToken: ct)).FailureCode.Should()
                .Be(ScanFailureCode.LengthMismatch);
            (await sut.ScanLocalFileAsync("/tmp/a.bin", 101, cancellationToken: ct)).FailureCode.Should()
                .Be(ScanFailureCode.PayloadTooLarge);

            // Exception classification matrix on ScanStreamAsync
            yara.Setup(s => s.GetRulesStatus())
                .Returns(
                    new YaraXRulesStatus
                    {
                        Version = 5,
                        RuleCount = 2,
                        SourceDescription = "mem",
                    });
            foreach (var (ex, expectedVerdict, expectedCode) in new (Exception, ScanVerdict, ScanFailureCode)[]
                     {
                         (new YaraXPayloadTooLargeException("too big"), ScanVerdict.Incomplete,
                             ScanFailureCode.PayloadTooLarge),
                         (new InvalidDataException("len"), ScanVerdict.Incomplete, ScanFailureCode.LengthMismatch),
                         (new FileNotFoundException("missing"), ScanVerdict.Failed, ScanFailureCode.PayloadNotFound),
                         (new DirectoryNotFoundException("dir"), ScanVerdict.Failed, ScanFailureCode.PayloadNotFound),
                         (new YaraXException(YaraXResultCode.ScanTimeout, "timeout"), ScanVerdict.Incomplete,
                             ScanFailureCode.ScanTimeout),
                         (new YaraXException(YaraXResultCode.InvalidArgument, "bad arg"), ScanVerdict.Failed,
                             ScanFailureCode.InvalidScanOptions),
                         (new TimeoutException("to"), ScanVerdict.Incomplete, ScanFailureCode.ScanTimeout),
                         (new InvalidOperationException("generic"), ScanVerdict.Failed, ScanFailureCode.ScanError),
                     })
            {
                yara.Setup(s => s.ScanStreamAsync(
                        It.IsAny<Stream>(),
                        It.IsAny<long?>(),
                        It.IsAny<YaraXScanOptions?>(),
                        It.IsAny<CancellationToken>()))
                    .ThrowsAsync(ex);
                var res = await sut.ScanStreamAsync(empty, 5, cancellationToken: ct);
                res.Verdict.Should().Be(expectedVerdict);
                res.FailureCode.Should().Be(expectedCode);
            }

            // YaraXStagingBusyException translates to FileScanStagingBusyException
            yara.Setup(s => s.ScanStreamAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<long?>(),
                    It.IsAny<YaraXScanOptions?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new YaraXStagingBusyException(10, 5, 1, 1));
            Func<Task<ScanEngineResult>> busyAct = async () =>
                await sut.ScanStreamAsync(empty, 5, cancellationToken: ct);
            await busyAct.Should().ThrowAsync<FileScanStagingBusyException>();
        }

        // Caller cancellation rethrows
        yara.Setup(s => s.ScanStreamAsync(
                It.IsAny<Stream>(),
                It.IsAny<long?>(),
                It.IsAny<YaraXScanOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream _,
                long? _,
                YaraXScanOptions? _,
                CancellationToken token) => DelayYaraAsync(token));
        using (var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
        {
            Func<Task<ScanEngineResult>> cancelAct = async () =>
            {
                await using var cancelStream = new MemoryStream();
                return await sut.ScanStreamAsync(cancelStream, 5, cancellationToken: cancelCts.Token);
            };
            await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        }

        // ScanLocalFileAsync: clean matching length, clean mismatched length, metadata types, exception
        yara.Setup(s => s.ScanFileAsync("/tmp/a.bin", It.IsAny<YaraXScanOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXScanResult
                {
                    ScannedBytes = 8,
                    Matches = [],
                });
        (await sut.ScanLocalFileAsync("/tmp/a.bin", 8, cancellationToken: ct)).Verdict.Should().Be(ScanVerdict.Clean);
        (await sut.ScanLocalFileAsync("/tmp/a.bin", 10, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);

        yara.Setup(s => s.ScanFileAsync("/tmp/meta.bin", It.IsAny<YaraXScanOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXScanResult
                {
                    ScannedBytes = 10,
                    Matches =
                    [
                        new YaraXRuleMatch
                        {
                            Identifier = "R1",
                            Namespace = " ",
                            Tags = [],
                            Metadata =
                            [
                                new YaraXMetadataEntry
                                {
                                    Identifier = " ",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = "skip",
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "i",
                                    ValueType = YaraXMetadataType.Integer,
                                    IntegerValue = 42,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "f",
                                    ValueType = YaraXMetadataType.Float,
                                    FloatValue = 1.5,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "bt",
                                    ValueType = YaraXMetadataType.Boolean,
                                    BooleanValue = true,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "bf",
                                    ValueType = YaraXMetadataType.Boolean,
                                    BooleanValue = false,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "s",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = null,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "b",
                                    ValueType = YaraXMetadataType.Bytes,
                                    BytesValue = [0xDE, 0xAD],
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "u",
                                    ValueType = (YaraXMetadataType)99,
                                    StringValue = "fallback",
                                },
                            ],
                        },
                        new YaraXRuleMatch
                        {
                            Identifier = "R2",
                            Namespace = "ns",
                            Tags = ["t1"],
                            Metadata =
                            [
                                new YaraXMetadataEntry
                                {
                                    Identifier = " ",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = "x",
                                },
                            ],
                        },
                        new YaraXRuleMatch
                        {
                            Identifier = "R3",
                            Namespace = "ns",
                            Tags = [],
                            Metadata = [],
                        },
                    ],
                });
        var metaRes = await sut.ScanLocalFileAsync("/tmp/meta.bin", 10, cancellationToken: ct);
        metaRes.Verdict.Should().Be(ScanVerdict.Infected);
        metaRes.Findings[0].Namespace.Should().BeNull();
        metaRes.Findings[0].Metadata!["i"].Should().Be("42");
        metaRes.Findings[0].Metadata!["f"].Should().Be("1.5");
        metaRes.Findings[0].Metadata!["bt"].Should().Be("true");
        metaRes.Findings[0].Metadata!["bf"].Should().Be("false");
        metaRes.Findings[0].Metadata!["s"].Should().BeEmpty();
        metaRes.Findings[0].Metadata!["b"].Should().Be("DEAD");
        metaRes.Findings[0].Metadata!["u"].Should().Be("fallback");
        metaRes.Findings[1].Metadata.Should().BeNull();

        yara.Setup(s => s.ScanFileAsync("/tmp/err.bin", It.IsAny<YaraXScanOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileNotFoundException("gone"));
        (await sut.ScanLocalFileAsync("/tmp/err.bin", 10, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);

        // YaraXSpoolCapacityMonitorAdapter
        ((Action)(() => _ = new YaraXSpoolCapacityMonitorAdapter(null!))).Should().Throw<ArgumentNullException>();
        var innerMonitor = new Mock<IYaraXSpoolCapacityMonitor>(MockBehavior.Strict);
        innerMonitor.SetupGet(m => m.SpoolBudgetBytes).Returns(1000);
        innerMonitor.SetupGet(m => m.AvailableSpoolBytes).Returns(700);
        innerMonitor.SetupGet(m => m.ActiveSpools).Returns(2);
        innerMonitor.SetupGet(m => m.MaxConcurrentSpools).Returns(8);
        innerMonitor.Setup(m => m.HasCapacity(500)).Returns(value: true);
        var monitorAdapter = new YaraXSpoolCapacityMonitorAdapter(innerMonitor.Object);
        monitorAdapter.SpoolBudgetBytes.Should().Be(1000);
        monitorAdapter.AvailableSpoolBytes.Should().Be(700);
        monitorAdapter.ActiveSpools.Should().Be(2);
        monitorAdapter.MaxConcurrentSpools.Should().Be(8);
        monitorAdapter.HasCapacity(500).Should().BeTrue();

        // YaraXEngineServiceCollectionExtensions (register with mocked IYaraXScannerService & IYaraXSpoolCapacityMonitor so no native rules are required)
        var s1 = new ServiceCollection();
        s1.AddFileScanYaraXEngine(configureYaraX: null, e => e.EngineName = "yx-a");
        s1.AddSingleton(yara.Object);
        s1.AddSingleton(innerMonitor.Object);
        await using (var sp1 = s1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IScanEngine>().EngineName.Should().Be("yx-a");
            sp1.GetRequiredService<ISpoolCapacityMonitor>().SpoolBudgetBytes.Should().Be(1000);
            sp1.GetServices<ScanEngineRegistration>().Should().ContainSingle(r => r.EngineName == "yarax");
        }

        var s1Default = new ServiceCollection();
        s1Default.AddFileScanYaraXEngine();
        s1Default.AddSingleton(yara.Object);
        await using (var sp1Def = s1Default.BuildServiceProvider())
        {
            sp1Def.GetRequiredService<IScanEngine>().EngineName.Should().Be(YaraXEngineOptions.DefaultEngineName);
        }

        var s2 = new ServiceCollection();
        s2.AddFileScanYaraXEngine(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["FileScan:Engines:YaraX:EngineName"] = "yx-cfg",
                    })
                .Build());
        s2.AddSingleton(yara.Object);
        await using var sp2 = s2.BuildServiceProvider();
        sp2.GetRequiredService<IScanEngine>().EngineName.Should().Be("yx-cfg");
    }

    [Fact]
    public async Task YaraXRemoteScanEngine_CoversAllRpcHttpErrorsVersionCacheLocalFilesAndDiAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var sampleFile = Path.Combine(_tempRoot, "remote-sample.bin");
        await File.WriteAllBytesAsync(sampleFile, [1, 2, 3, 4], ct);

        var grpc = new Mock<IYaraXGrpcScannerClient>(MockBehavior.Strict);
        var http = new Mock<IYaraXScannerClient>(MockBehavior.Strict);

        var grpcEngine = new YaraXRemoteScanEngine(
            grpc.Object,
            Options.Create(
                new YaraXRemoteEngineOptions
                {
                    EngineName = " ",
                    MaximumFileBytes = 50,
                    VersionCacheDuration = TimeSpan.Zero,
                }));
        grpcEngine.EngineName.Should().Be(YaraXRemoteEngineOptions.DefaultEngineName);
        grpcEngine.MaximumFileBytes.Should().Be(50);

        var httpEngine = new YaraXRemoteScanEngine(http.Object);
        httpEngine.EngineName.Should().Be(YaraXRemoteEngineOptions.DefaultEngineName);

        // Health error + cancel
        http.Setup(c => c.GetRulesStatusAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
        (await httpEngine.CheckHealthAsync(ct)).IsHealthy.Should().BeFalse();

        using (var cancelCts = new CancellationTokenSource())
        {
            await cancelCts.CancelAsync();
            grpc.Setup(c => c.GetRulesStatusAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cancelCts.Token));
            Func<Task<ScanEngineHealth>> cancelHealthAct =
                async () => await grpcEngine.CheckHealthAsync(cancelCts.Token);
            await cancelHealthAct.Should().ThrowAsync<OperationCanceledException>();
        }

        // Validation errors on ScanStreamAsync & ScanLocalFileAsync
        await using var ms = new MemoryStream([1, 2, 3, 4]);
        (await grpcEngine.ScanStreamAsync(ms, -1, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);
        (await grpcEngine.ScanStreamAsync(ms, 51, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadTooLarge);
        (await grpcEngine.ScanLocalFileAsync(sampleFile, -1, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.LengthMismatch);
        (await grpcEngine.ScanLocalFileAsync(sampleFile, 51, cancellationToken: ct)).FailureCode.Should()
            .Be(ScanFailureCode.PayloadTooLarge);
        (await grpcEngine.ScanLocalFileAsync(Path.Combine(_tempRoot, "missing.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);
        (await grpcEngine.ScanLocalFileAsync(Path.Combine(_tempRoot, "missing-dir", "a.bin"), 4, cancellationToken: ct))
            .FailureCode.Should()
            .Be(ScanFailureCode.PayloadNotFound);
        Func<Task<ScanEngineResult>> relAct = async () =>
            await grpcEngine.ScanLocalFileAsync("rel/file.bin", 4, cancellationToken: ct);
        await relAct.Should().ThrowAsync<ArgumentException>();

        // Local file scan succeeds and maps all metadata types via YaraXRemoteResultMapper; version fetch fails silently
        grpc.Setup(c => c.GetRulesStatusAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("no ver"));
        grpc.Setup(c => c.ScanStreamAsync(
                It.IsAny<Stream>(),
                4,
                It.IsAny<YaraXScanOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXScanResult
                {
                    ScannedBytes = 4,
                    Matches =
                    [
                        new YaraXRuleMatch
                        {
                            Identifier = "Rem1",
                            Namespace = " ",
                            Tags = ["tag1"],
                            Metadata =
                            [
                                new YaraXMetadataEntry
                                {
                                    Identifier = " ",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = "skip",
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "i",
                                    ValueType = YaraXMetadataType.Integer,
                                    IntegerValue = 7,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "f",
                                    ValueType = YaraXMetadataType.Float,
                                    FloatValue = 2.5,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "bt",
                                    ValueType = YaraXMetadataType.Boolean,
                                    BooleanValue = true,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "bf",
                                    ValueType = YaraXMetadataType.Boolean,
                                    BooleanValue = false,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "s",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = null,
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "b",
                                    ValueType = YaraXMetadataType.Bytes,
                                    BytesValue = [0xCA, 0xFE],
                                },
                                new YaraXMetadataEntry
                                {
                                    Identifier = "u",
                                    ValueType = (YaraXMetadataType)99,
                                    StringValue = "x",
                                },
                            ],
                        },
                        new YaraXRuleMatch
                        {
                            Identifier = "Rem2",
                            Namespace = "ns",
                            Metadata =
                            [
                                new YaraXMetadataEntry
                                {
                                    Identifier = " ",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = "x",
                                },
                            ],
                        },
                    ],
                });
        var localRes = await grpcEngine.ScanLocalFileAsync(sampleFile, 4, cancellationToken: ct);
        localRes.Verdict.Should().Be(ScanVerdict.Infected);
        localRes.RulesOrDatabaseVersion.Should().BeNull();
        localRes.Findings[0].Metadata!["b"].Should().Be("CAFE");
        localRes.Findings[1].Metadata.Should().BeNull();

        // IncludeVersionInResults = false skips remote GetRulesStatusAsync
        var noVerEngine = new YaraXRemoteScanEngine(
            grpc.Object,
            Options.Create(
                new YaraXRemoteEngineOptions
                {
                    IncludeVersionInResults = false,
                }));
        (await noVerEngine.ScanLocalFileAsync(sampleFile, 4, cancellationToken: ct)).RulesOrDatabaseVersion.Should()
            .BeNull();

        // Caller cancellation mid-call rethrows in HandleRemoteException
        SetupDelayedGrpcScan(grpc);
        using (var callerCancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
        {
            Func<Task<ScanEngineResult>> remoteCancelAct = async () =>
                await grpcEngine.ScanStreamAsync(ms, 4, cancellationToken: callerCancelCts.Token);
            await remoteCancelAct.Should().ThrowAsync<OperationCanceledException>();
        }

        // All RpcException StatusCodes
        foreach (var (status, expectedVerdict, expectedCode) in new (StatusCode, ScanVerdict, ScanFailureCode)[]
                 {
                     (StatusCode.ResourceExhausted, ScanVerdict.Incomplete, ScanFailureCode.PayloadTooLarge),
                     (StatusCode.DeadlineExceeded, ScanVerdict.Failed, ScanFailureCode.ScanTimeout),
                     (StatusCode.Unauthenticated, ScanVerdict.Failed, ScanFailureCode.AuthenticationFailed),
                     (StatusCode.PermissionDenied, ScanVerdict.Failed, ScanFailureCode.AuthenticationFailed),
                     (StatusCode.InvalidArgument, ScanVerdict.Failed, ScanFailureCode.InvalidScanOptions),
                     (StatusCode.Unavailable, ScanVerdict.Failed, ScanFailureCode.EngineUnavailable),
                 })
        {
            grpc.Setup(c => c.ScanStreamAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<long?>(),
                    It.IsAny<YaraXScanOptions?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new RpcException(new Status(status, "rpc err")));
            var res = await grpcEngine.ScanStreamAsync(ms, 4, cancellationToken: ct);
            res.Verdict.Should().Be(expectedVerdict);
            res.FailureCode.Should().Be(expectedCode);
        }

        // All HttpRequestException HttpStatusCodes + non-HTTP/RPC exceptions
        foreach (var (ex, expectedVerdict, expectedCode) in new (Exception, ScanVerdict, ScanFailureCode)[]
                 {
                     (new HttpRequestException("413", inner: null, HttpStatusCode.RequestEntityTooLarge),
                         ScanVerdict.Incomplete, ScanFailureCode.PayloadTooLarge),
                     (new HttpRequestException("408", inner: null, HttpStatusCode.RequestTimeout), ScanVerdict.Failed,
                         ScanFailureCode.ScanTimeout),
                     (new HttpRequestException("504", inner: null, HttpStatusCode.GatewayTimeout), ScanVerdict.Failed,
                         ScanFailureCode.ScanTimeout),
                     (new HttpRequestException("401", inner: null, HttpStatusCode.Unauthorized), ScanVerdict.Failed,
                         ScanFailureCode.AuthenticationFailed),
                     (new HttpRequestException("403", inner: null, HttpStatusCode.Forbidden), ScanVerdict.Failed,
                         ScanFailureCode.AuthenticationFailed),
                     (new HttpRequestException("400", inner: null, HttpStatusCode.BadRequest), ScanVerdict.Failed,
                         ScanFailureCode.InvalidScanOptions),
                     (new HttpRequestException("422", inner: null, HttpStatusCode.UnprocessableEntity),
                         ScanVerdict.Failed, ScanFailureCode.InvalidScanOptions),
                     (new HttpRequestException("500", inner: null, HttpStatusCode.InternalServerError),
                         ScanVerdict.Failed, ScanFailureCode.EngineUnavailable),
                     (new InvalidDataException("len"), ScanVerdict.Incomplete, ScanFailureCode.LengthMismatch),
                     (new TimeoutException("to"), ScanVerdict.Failed, ScanFailureCode.ScanTimeout),
                     (new ArgumentException("bad"), ScanVerdict.Failed, ScanFailureCode.InvalidScanOptions),
                     (new InvalidOperationException("oops"), ScanVerdict.Failed, ScanFailureCode.EngineUnavailable),
                 })
        {
            http.Setup(c => c.ScanStreamAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<long?>(),
                    It.IsAny<YaraXScanOptions?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(ex);
            var res = await httpEngine.ScanStreamAsync(ms, 4, cancellationToken: ct);
            res.Verdict.Should().Be(expectedVerdict);
            res.FailureCode.Should().Be(expectedCode);
        }

        // Service collection extensions (HTTP Action, gRPC Action, config Http, config Grpc)
        var httpActSvc = new ServiceCollection();
        httpActSvc.AddFileScanYaraXRemoteHttpEngine(
            c => c.Url = "https://localhost:5001",
            e => e.EngineName = "rem-http");
        await using (var sp = httpActSvc.BuildServiceProvider())
        {
            sp.GetRequiredService<IScanEngine>().EngineName.Should().Be("rem-http");
        }

        var grpcActSvc = new ServiceCollection();
        grpcActSvc.AddFileScanYaraXRemoteGrpcEngine(
            c => c.Url = "https://localhost:5002",
            e => e.EngineName = "rem-grpc");
        await using (var sp = grpcActSvc.BuildServiceProvider())
        {
            sp.GetRequiredService<IScanEngine>().EngineName.Should().Be("rem-grpc");
        }

        var cfgHttp = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["YaraXClient:Url"] = "https://localhost:5001",
                    ["FileScan:Engines:YaraXRemote:Transport"] = "Http",
                    ["FileScan:Engines:YaraXRemote:EngineName"] = "cfg-http",
                })
            .Build();
        var cfgHttpSvc = new ServiceCollection();
        cfgHttpSvc.AddFileScanYaraXRemoteEngine(cfgHttp);
        await using (var sp = cfgHttpSvc.BuildServiceProvider())
        {
            sp.GetRequiredService<IScanEngine>().EngineName.Should().Be("cfg-http");
        }

        var cfgGrpc = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["YaraXGrpcClient:Url"] = "https://localhost:5002",
                    ["FileScan:Engines:YaraXRemote:Transport"] = "Grpc",
                    ["FileScan:Engines:YaraXRemote:EngineName"] = "cfg-grpc",
                })
            .Build();
        var cfgGrpcSvc = new ServiceCollection();
        cfgGrpcSvc.AddFileScanYaraXRemoteEngine(cfgGrpc);
        await using (var sp = cfgGrpcSvc.BuildServiceProvider())
        {
            sp.GetRequiredService<IScanEngine>().EngineName.Should().Be("cfg-grpc");
        }
    }

    private static async Task<ClamAvScanResult> DelayClamAvAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), token);
        return new ClamAvScanResult
        {
            Verdict = ClamAvScanVerdict.Clean,
            RawResponse = "OK",
        };
    }

    private static void SetupDelayedGrpcScan(Mock<IYaraXGrpcScannerClient> grpc) =>
        grpc.Setup(c => c.ScanStreamAsync(
                It.IsAny<Stream>(),
                It.IsAny<long?>(),
                It.IsAny<YaraXScanOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream _,
                long? _,
                YaraXScanOptions? _,
                CancellationToken token) => DelayYaraAsync(token));

    private static async Task<YaraXScanResult> DelayYaraAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), token);
        return new YaraXScanResult();
    }
}
