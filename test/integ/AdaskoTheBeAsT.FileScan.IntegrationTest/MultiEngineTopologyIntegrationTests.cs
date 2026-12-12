#pragma warning disable IDISP001, SCS0018, SEC0112, SEC0116 // Integration tests manage isolated temp dirs, HTTP listeners, and streams.

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Engine.Composite;
using AdaskoTheBeAsT.Messaging.Webhook;
using AdaskoTheBeAsT.Storage.FileSystem;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.IntegrationTest;

public sealed class MultiEngineTopologyIntegrationTests(
    YaraXLiveFixture yaraFixture,
    ClamAvContainerFixture clamFixture)
    : IClassFixture<YaraXLiveFixture>,
        IClassFixture<ClamAvContainerFixture>
{
    [Fact]
    public async Task YaraXLiveEngine_ScansCleanInfectedAndLocalFileMmapAccuratelyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var health = await yaraFixture.Engine.CheckHealthAsync(ct);
        health.IsHealthy.Should().BeTrue();
        health.EngineName.Should().Be("yarax");
        health.RulesOrDatabaseVersion.Should().NotBeNullOrWhiteSpace();

        // Clean stream
        await using var cleanStream = new MemoryStream(Encoding.UTF8.GetBytes("completely benign document content"));
        var cleanRes = await yaraFixture.Engine.ScanStreamAsync(
            cleanStream,
            expectedLength: cleanStream.Length,
            cancellationToken: ct);
        cleanRes.Verdict.Should().Be(ScanVerdict.Clean);
        cleanRes.Findings.Should().BeEmpty();

        // Infected stream (EICAR)
        await using var eicarStream = new MemoryStream(ClamAvContainerFixture.EicarPayload);
        var eicarRes = await yaraFixture.Engine.ScanStreamAsync(
            eicarStream,
            expectedLength: ClamAvContainerFixture.EicarPayload.LongLength,
            options: new ScanEngineOptions
            {
                IncludeTags = true,
                IncludeMetadata = true,
            },
            cancellationToken: ct);
        eicarRes.Verdict.Should().Be(ScanVerdict.Infected);
        eicarRes.Findings.Should()
            .ContainSingle(f => string.Equals(f.Identifier, "Eicar_YaraX_Rule", StringComparison.Ordinal));
        eicarRes.Findings[0].Tags.Should().Contain("eicar");
        eicarRes.Findings[0].Metadata!["severity"].Should().Be("high");

        // Zero-copy local file scan (SupportsTrustedLocalFilePath == true)
        var tempFile = Path.Combine(Path.GetTempPath(), $"filescan-local-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, ClamAvContainerFixture.YaraOnlyPayload, ct);
            var localRes = await yaraFixture.Engine.ScanLocalFileAsync(
                tempFile,
                ClamAvContainerFixture.YaraOnlyPayload.LongLength,
                cancellationToken: ct);
            localRes.Verdict.Should().Be(ScanVerdict.Infected);
            localRes.Findings.Should()
                .ContainSingle(f => string.Equals(f.Identifier, "YaraOnly_Marker_Rule", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task TopologyA_CompositeYaraXAndClamAvLive_EnforcesUnanimousCleanAndSingleSpoolFanOutAsync()
    {
        if (!clamFixture.IsEnabled)
        {
            Assert.Skip(clamFixture.SkipReason);
        }

        var ct = TestContext.Current.CancellationToken;
        using var clamClient = clamFixture.CreateClient();
        var clamEngine = ClamAvContainerFixture.CreateEngine(clamClient);

        var spoolDir = Path.Combine(Path.GetTempPath(), $"filescan-topo-a-spool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(spoolDir);
        try
        {
            var spoolManager = new FileScanSpoolManager(
                Options.Create(
                    new FileScanSpoolOptions
                    {
                        TempDirectory = spoolDir,
                    }));
            var composite = new CompositeScanEngine(
                [yaraFixture.Engine, clamEngine],
                spoolManager,
                Options.Create(
                    new CompositeEngineOptions
                    {
                        InMemoryThresholdBytes = 1024,
                    }));

            // Health aggregates both live engines
            var health = await composite.CheckHealthAsync(ct);
            health.IsHealthy.Should().BeTrue();
            health.Description.Should().Contain("yarax=healthy");
            health.Description.Should().Contain("clamav=healthy");

            // 1. Clean payload -> both engines clean -> unanimous Clean
            var cleanBytes = Encoding.UTF8.GetBytes("benign multi-engine payload");
            await using (var s = new MemoryStream(cleanBytes))
            {
                var res = await composite.ScanStreamAsync(
                    s,
                    expectedLength: cleanBytes.LongLength,
                    cancellationToken: ct);
                res.Verdict.Should().Be(ScanVerdict.Clean);
                res.SubResults.Should().HaveCount(2);
                res.SubResults.Should().OnlyContain(r => r.Verdict == ScanVerdict.Clean);
            }

            // 2. YARA-X only marker -> fail-closed Infected
            await using (var s = new MemoryStream(ClamAvContainerFixture.YaraOnlyPayload))
            {
                var res = await composite.ScanStreamAsync(
                    s,
                    expectedLength: ClamAvContainerFixture.YaraOnlyPayload.LongLength,
                    cancellationToken: ct);
                res.Verdict.Should().Be(ScanVerdict.Infected);
                res.Findings.Should()
                    .Contain(f => string.Equals(f.EngineName, "yarax", StringComparison.Ordinal)
                                  && string.Equals(f.Identifier, "YaraOnly_Marker_Rule", StringComparison.Ordinal));
            }

            // 3. ClamAV only marker -> fail-closed Infected
            await using (var s = new MemoryStream(ClamAvContainerFixture.ClamOnlyPayload))
            {
                var res = await composite.ScanStreamAsync(
                    s,
                    expectedLength: ClamAvContainerFixture.ClamOnlyPayload.LongLength,
                    cancellationToken: ct);
                res.Verdict.Should().Be(ScanVerdict.Infected);
                res.Findings.Should()
                    .Contain(f => string.Equals(f.EngineName, "clamav", StringComparison.Ordinal)
                                  && f.Identifier.StartsWith(
                                      ClamAvContainerFixture.ClamOnlySignature,
                                      StringComparison.Ordinal));
            }

            // 4. Dual-engine match (EICAR) -> Infected
            await using (var s = new MemoryStream(ClamAvContainerFixture.EicarPayload))
            {
                var res = await composite.ScanStreamAsync(
                    s,
                    expectedLength: ClamAvContainerFixture.EicarPayload.LongLength,
                    cancellationToken: ct);
                res.Verdict.Should().Be(ScanVerdict.Infected);
                res.Findings.Should().NotBeEmpty();
            }

            // 5. Large clean payload over InMemoryThresholdBytes (1 KiB) -> spooled ONCE, YARA-X mmap + ClamAV stream, zero leaked files
            var largeClean = new byte[64 * 1024];
            Array.Fill(largeClean, (byte)'A');
            await using (var s = new MemoryStream(largeClean))
            {
                var res = await composite.ScanStreamAsync(
                    s,
                    expectedLength: largeClean.LongLength,
                    cancellationToken: ct);
                res.Verdict.Should().Be(ScanVerdict.Clean);
                res.ScannedBytes.Should().Be(largeClean.LongLength);
                res.SubResults.Should().HaveCount(2);
            }

            spoolManager.ActiveSpools.Should().Be(0);
            Directory.GetFiles(spoolDir).Should().BeEmpty();

            // 6. Live ClamAV zRELOAD keeps daemon healthy
            await clamClient.ReloadAsync(ct);
            var healthAfterReload = await clamEngine.CheckHealthAsync(ct);
            healthAfterReload.IsHealthy.Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(spoolDir))
            {
                Directory.Delete(spoolDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WorkerPipelineEndToEnd_ScansFileSystemWithCompositeEnginesAndDeliversSignedWebhookAsync()
    {
        if (!clamFixture.IsEnabled)
        {
            Assert.Skip(clamFixture.SkipReason);
        }

        var ct = TestContext.Current.CancellationToken;
        var rootDir = Path.Combine(Path.GetTempPath(), $"filescan-worker-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);

        var receivedBodies = new ConcurrentBag<string>();
        var receivedSignatures = new ConcurrentBag<string>();

        var webhookPort = GetFreeTcpPort();
        var webhookBaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{webhookPort}");
        var webhookBuilder = WebApplication.CreateBuilder();
        webhookBuilder.Configuration["AllowedHosts"] = "*";
        webhookBuilder.WebHost.UseUrls(webhookBaseUrl);
        await using var webhookApp = webhookBuilder.Build();
        webhookApp.MapPost(
            "/verdicts",
            async (HttpRequest request) =>
            {
                using var reader = new StreamReader(request.Body, Encoding.UTF8);
                receivedBodies.Add(await reader.ReadToEndAsync(request.HttpContext.RequestAborted));
                if (request.Headers.TryGetValue(WebhookHmacSigner.DefaultSignatureHeaderName, out var sig))
                {
                    receivedSignatures.Add(sig.ToString());
                }

                return Results.Ok();
            });
        await webhookApp.StartAsync(ct);

        try
        {
            await File.WriteAllBytesAsync(
                Path.Combine(rootDir, "suspicious.bin"),
                ClamAvContainerFixture.ClamOnlyPayload,
                ct);

            using var clamClient = clamFixture.CreateClient();
            var clamEngine = ClamAvContainerFixture.CreateEngine(clamClient);
            var composite = new CompositeScanEngine([yaraFixture.Engine, clamEngine]);

            var store = new StoragePayloadStoreAdapter(
                new FileSystemStorage(
                    new FileSystemStorageOptions
                    {
                        StoreName = "dropzone",
                        RootDirectory = rootDir,
                        AllowDirectLocalPath = false,
                    }));

            using var httpClient = new HttpClient();
            var factoryMock = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            factoryMock.Setup(f => f.CreateClient("webhook-e2e")).Returns(httpClient);

            var webhookPublisher = new WebhookMessagePublisher(
                new WebhookPublisherOptions
                {
                    PublisherName = "webhook-primary",
                    EndpointUri = $"{webhookBaseUrl}/verdicts",
                    HmacSecret = "integration-test-hmac-secret-key-0123456789",
                    AllowPrivateNetworkTargets = true,
                    AllowInsecureHttpForTesting = true,
                },
                factoryMock.Object,
                "webhook-e2e");
            var webhookSink = new MessagingVerdictSink(webhookPublisher);

            var processor = new ScanJobProcessor(
                new ReferenceScannerService(new PayloadStoreResolver([store]), composite),
                new VerdictSinkResolver(
                    [webhookSink],
                    Options.Create(
                        new WorkerPipelineOptions
                        {
                            DefaultVerdictSinkName = "webhook-primary",
                        })),
                composite);

            var leaseMock = new Mock<IScanJobLease>(MockBehavior.Strict);
            leaseMock.SetupGet(l => l.Job)
                .Returns(
                    new ScanJob
                    {
                        JobId = "e2e-job-1",
                        CorrelationId = "e2e-corr-1",
                        StoreName = "dropzone",
                        ObjectKey = "suspicious.bin",
                    });
            leaseMock.SetupGet(l => l.DeliveryId).Returns("del-e2e-1");
            leaseMock.SetupGet(l => l.DeliveryCount).Returns(1);
            leaseMock.SetupGet(l => l.RecommendedRenewInterval).Returns((TimeSpan?)null);
            leaseMock.SetupGet(l => l.TraceParent).Returns((string?)null);
            leaseMock.SetupGet(l => l.TraceState).Returns((string?)null);
            leaseMock.SetupGet(l => l.ParseFailureReason).Returns((string?)null);
            leaseMock.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            var outcome = await processor.ProcessAsync(leaseMock.Object, ct);

            outcome.Should().Be(JobProcessingOutcome.CompletedInfected);
            receivedBodies.Should().ContainSingle();
            receivedSignatures.Should().ContainSingle();

            var verdictJson = receivedBodies.Single();
            var parsed = JsonSerializer.Deserialize(verdictJson, FileScanJsonSerializerContext.Default.ScanJobResult);
            parsed.Should().NotBeNull();
            parsed.JobId.Should().Be("e2e-job-1");
            parsed.Verdict.Should().Be(ScanVerdict.Infected);
            parsed.Engines.Should()
                .Contain(e => string.Equals(e.EngineName, "clamav", StringComparison.Ordinal)
                              && e.Verdict == ScanVerdict.Infected);
        }
        finally
        {
            await webhookApp.StopAsync(ct);
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
