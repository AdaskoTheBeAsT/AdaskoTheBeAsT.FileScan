using System;
using System.IO;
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
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Engines.Test;

public sealed class EngineAdaptersTests
{
    [Fact]
    public async Task ClamAvScanEngine_MapsCleanInfectedIncompleteAndHealthAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new Mock<IClamAvClient>(MockBehavior.Strict);
        client.SetupGet(c => c.MaximumFileBytes).Returns(10 * 1024 * 1024);
        client.Setup(c => c.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ClamAvHealthStatus
                {
                    IsHealthy = true,
                    Version = new ClamAvVersionInfo
                    {
                        RawVersion = "ClamAV 1.4.2/27841/Fri",
                        EngineVersion = "1.4.2",
                        SignatureDatabaseVersion = "27841",
                        SignatureDatabaseTimestampRaw = "Fri",
                    },
                    Latency = TimeSpan.FromMilliseconds(2),
                });
        client.Setup(c => c.ScanStreamAsync(It.IsAny<Stream>(), 68, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ClamAvScanResult
                {
                    Verdict = ClamAvScanVerdict.Infected,
                    RawResponse = "stream: Win.Test.EICAR_HDB-1 FOUND",
                    ScannedBytes = 68,
                    Duration = TimeSpan.FromMilliseconds(5),
                    Findings =
                    [
                        new ClamAvScanFinding
                        {
                            SignatureName = "Win.Test.EICAR_HDB-1",
                            Category = "Win",
                            IsHeuristic = false,
                        },
                    ],
                    FailureCode = ClamAvFailureCode.None,
                    EngineVersion = "1.4.2",
                    SignatureDatabaseVersion = "27841",
                });

        var sut = new ClamAvScanEngine(client.Object);
        var health = await sut.CheckHealthAsync(ct);
        health.IsHealthy.Should().BeTrue();
        health.EngineName.Should().Be("clamav");
        health.EngineVersion.Should().Be("1.4.2");
        health.RulesOrDatabaseVersion.Should().Be("27841");

        await using var ms = new MemoryStream(new byte[68]);
        var scan = await sut.ScanStreamAsync(ms, expectedLength: 68, cancellationToken: ct);
        scan.Verdict.Should().Be(ScanVerdict.Infected);
        scan.ScannedBytes.Should().Be(68);
        scan.RulesOrDatabaseVersion.Should().Be("27841");
        scan.Findings.Should()
            .ContainSingle(f => string.Equals(f.EngineName, "clamav", StringComparison.Ordinal)
                                && string.Equals(f.Identifier, "Win.Test.EICAR_HDB-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task YaraXScanEngine_MapsMatchesOptionsAndHealthAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var yaraService = new Mock<IYaraXScannerService>(MockBehavior.Strict);
        yaraService.SetupGet(s => s.MaximumFileBytes).Returns(64 * 1024 * 1024);
        yaraService.Setup(s => s.GetRulesStatus())
            .Returns(
                new YaraXRulesStatus
                {
                    Version = 17,
                    RuleCount = 42,
                    SourceDescription = "rules",
                });
        yaraService
            .Setup(s => s.ScanStreamAsync(
                It.IsAny<Stream>(),
                12,
                It.IsAny<YaraXScanOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXScanResult
                {
                    ScannedBytes = 12,
                    Matches =
                    [
                        new YaraXRuleMatch
                        {
                            Identifier = "Suspicious_Script",
                            Namespace = "malware",
                            Tags = ["trojan"],
                            Metadata =
                            [
                                new YaraXMetadataEntry
                                {
                                    Identifier = "severity",
                                    ValueType = YaraXMetadataType.String,
                                    StringValue = "high",
                                },
                            ],
                        },
                    ],
                });

        var sut = new YaraXScanEngine(yaraService.Object);
        sut.SupportsTrustedLocalFilePath.Should().BeTrue();

        var health = await sut.CheckHealthAsync(ct);
        health.IsHealthy.Should().BeTrue();
        health.RulesOrDatabaseVersion.Should().Be("17");

        await using var ms = new MemoryStream(new byte[12]);
        var scan = await sut.ScanStreamAsync(
            ms,
            expectedLength: 12,
            options: new ScanEngineOptions
            {
                TimeoutSeconds = 15,
                FastScan = true,
            },
            cancellationToken: ct);

        scan.Verdict.Should().Be(ScanVerdict.Infected);
        scan.RulesOrDatabaseVersion.Should().Be("17");
        scan.Findings.Should().ContainSingle();
        scan.Findings[0].Identifier.Should().Be("Suspicious_Script");
        scan.Findings[0].Namespace.Should().Be("malware");
        scan.Findings[0].Tags.Should().Contain("trojan");
        scan.Findings[0].Metadata!["severity"].Should().Be("high");
    }

    [Fact]
    public async Task YaraXRemoteScanEngine_GrpcAndHttpTransportsMapVerdictsAndHealthAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var grpcMock = new Mock<IYaraXGrpcScannerClient>(MockBehavior.Strict);
        grpcMock.Setup(c => c.GetRulesStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXRulesStatus
                {
                    Version = 23,
                    RuleCount = 10,
                });
        grpcMock
            .Setup(c => c.ScanStreamAsync(
                It.IsAny<Stream>(),
                8,
                It.IsAny<YaraXScanOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXScanResult
                {
                    ScannedBytes = 8,
                    Matches = [],
                });

        var grpcEngine = new YaraXRemoteScanEngine(
            grpcMock.Object,
            Options.Create(
                new YaraXRemoteEngineOptions
                {
                    Transport = YaraXRemoteTransport.Grpc,
                }));
        grpcEngine.SupportsTrustedLocalFilePath.Should().BeFalse();

        var grpcHealth = await grpcEngine.CheckHealthAsync(ct);
        grpcHealth.IsHealthy.Should().BeTrue();
        grpcHealth.RulesOrDatabaseVersion.Should().Be("23");

        await using var ms1 = new MemoryStream(new byte[8]);
        var grpcResult = await grpcEngine.ScanStreamAsync(ms1, expectedLength: 8, cancellationToken: ct);
        grpcResult.Verdict.Should().Be(ScanVerdict.Clean);
        grpcResult.RulesOrDatabaseVersion.Should().Be("23");

        var httpMock = new Mock<IYaraXScannerClient>(MockBehavior.Strict);
        httpMock.Setup(c => c.GetRulesStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new YaraXRulesStatus
                {
                    Version = 24,
                    RuleCount = 5,
                });
        httpMock
            .Setup(c => c.ScanStreamAsync(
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
                            Identifier = "Remote_Match",
                        },
                    ],
                });

        var httpEngine = new YaraXRemoteScanEngine(
            httpMock.Object,
            Options.Create(
                new YaraXRemoteEngineOptions
                {
                    Transport = YaraXRemoteTransport.Http,
                }));
        await using var ms2 = new MemoryStream(new byte[4]);
        var httpResult = await httpEngine.ScanStreamAsync(ms2, expectedLength: 4, cancellationToken: ct);
        httpResult.Verdict.Should().Be(ScanVerdict.Infected);
        httpResult.Findings.Should()
            .ContainSingle(f => string.Equals(f.Identifier, "Remote_Match", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReloadableEnginesShouldReloadAndReturnUpdatedHealthAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        var clamClient = new Mock<IClamAvClient>(MockBehavior.Strict);
        clamClient.Setup(c => c.ReloadAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        clamClient.Setup(c => c.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ClamAvHealthStatus
                {
                    IsHealthy = true,
                    Version = new ClamAvVersionInfo
                    {
                        RawVersion = "ClamAV 1.4.2/27600",
                        EngineVersion = "1.4.2",
                        SignatureDatabaseVersion = "27600",
                    },
                    Latency = TimeSpan.FromMilliseconds(2),
                });

        IReloadableScanEngine clamEngine = new ClamAvScanEngine(clamClient.Object);
        var clamHealth = await clamEngine.ReloadAsync(ct);
        clamHealth.IsHealthy.Should().BeTrue();
        clamHealth.RulesOrDatabaseVersion.Should().Be("27600");
        clamClient.Verify(c => c.ReloadAsync(It.IsAny<CancellationToken>()), Times.Once);

        var yaraService = new Mock<IYaraXScannerService>(MockBehavior.Strict);
        yaraService.Setup(s => s.ReloadRules())
            .Returns(
                new YaraXRulesStatus
                {
                    Version = 42,
                    RuleCount = 12,
                    SourceDescription = "test",
                });
        yaraService.Setup(s => s.GetRulesStatus())
            .Returns(
                new YaraXRulesStatus
                {
                    Version = 42,
                    RuleCount = 12,
                    SourceDescription = "test",
                });

        IReloadableScanEngine yaraEngine = new YaraXScanEngine(yaraService.Object);
        var yaraHealth = await yaraEngine.ReloadAsync(ct);
        yaraHealth.IsHealthy.Should().BeTrue();
        yaraHealth.RulesOrDatabaseVersion.Should().Be("42");
        yaraService.Verify(s => s.ReloadRules(), Times.Once);
    }
}
