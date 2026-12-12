#pragma warning disable IDISP001, IDISP003, IDISP004, SCS0018, SEC0112, SEC0116 // Integration tests manage Kestrel factories, gRPC channels, and temp dirs.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Client.Grpc;
using AdaskoTheBeAsT.FileScan.Client.Http;
using AdaskoTheBeAsT.FileScan.Contracts;
using AwesomeAssertions;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.IntegrationTest;

public sealed class WebApiHttpAndGrpcIntegrationTests(
    YaraXLiveFixture yaraFixture,
    ClamAvContainerFixture clamFixture)
    : IClassFixture<YaraXLiveFixture>,
        IClassFixture<ClamAvContainerFixture>
{
    [Fact]
    public async Task WebApi_YaraXOnly_ServesHealthRestAndGrpcOverRealKestrelSocketsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var storeDir = Path.Combine(Path.GetTempPath(), $"filescan-webapi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storeDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(storeDir, "safe.txt"), "hello world clean payload", ct);
            await File.WriteAllBytesAsync(
                Path.Combine(storeDir, "marker.bin"),
                ClamAvContainerFixture.YaraOnlyPayload,
                ct);

            var httpPort = GetFreeTcpPort();
            var grpcPort = GetFreeTcpPort();
            var httpUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{httpPort}");
            var grpcUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}");

            await using var factory = new KestrelFileScanFactory(
                httpPort,
                grpcPort,
                storeDir,
                enabledEngines: ["yarax"],
                extraConfig: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["YaraXConfiguration:RulesDirectory"] = yaraFixture.RulesDirectory,
                });
            factory.StartServer();

            // 1. Typed HTTP client + health probes + security headers
            using var rawHttp = new HttpClient
            {
                BaseAddress = new Uri($"{httpUrl}/"),
            };
            var liveResp = await rawHttp.GetAsync(new Uri("/health/live", UriKind.Relative), ct);
            liveResp.StatusCode.Should().Be(HttpStatusCode.OK);
            liveResp.Headers.Server.Should().BeEmpty();

            var readyResp = await rawHttp.GetAsync(new Uri("/health/ready", UriKind.Relative), ct);
            readyResp.StatusCode.Should().Be(HttpStatusCode.OK);

            var optsMonitor = new Mock<IOptionsMonitor<FileScanClientOptions>>(MockBehavior.Strict);
            optsMonitor.SetupGet(m => m.CurrentValue)
                .Returns(
                    new FileScanClientOptions
                    {
                        Url = httpUrl,
                    });
            var httpScanner = new FileScanScannerClient(rawHttp, optsMonitor.Object);

            var status = await httpScanner.GetEnginesStatusAsync(ct);
            status.AllHealthy.Should().BeTrue();
            status.Engines.Should().ContainSingle(e => string.Equals(e.EngineName, "yarax", StringComparison.Ordinal));

            var cleanHttp = await httpScanner.ScanBytesAsync(
                Encoding.UTF8.GetBytes("safe content"),
                cancellationToken: ct);
            cleanHttp.Verdict.Should().Be(ScanVerdict.Clean);

            var infectedHttp = await httpScanner.ScanBytesAsync(
                ClamAvContainerFixture.EicarPayload,
                cancellationToken: ct);
            infectedHttp.Verdict.Should().Be(ScanVerdict.Infected);
            infectedHttp.Engines.Should().ContainSingle(e => e.Findings.Count > 0);

            var refHttp = await httpScanner.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "local-store",
                    ObjectKey = "marker.bin",
                },
                ct);
            refHttp.Verdict.Should().Be(ScanVerdict.Infected);
            refHttp.StoreName.Should().Be("local-store");

            // 2. Typed gRPC client over real HTTP/2 Kestrel port
            using var channel = GrpcChannel.ForAddress(grpcUrl);
            using var grpcScanner = new FileScanGrpcScannerClient(channel);

            var grpcStatus = await grpcScanner.GetEnginesStatusAsync(ct);
            grpcStatus.AllHealthy.Should().BeTrue();
            grpcStatus.Engines.Should()
                .ContainSingle(e => string.Equals(e.EngineName, "yarax", StringComparison.Ordinal));

            await using var eicarStream = new MemoryStream(ClamAvContainerFixture.EicarPayload);
            var grpcInfected = await grpcScanner.ScanStreamAsync(
                eicarStream,
                expectedLength: ClamAvContainerFixture.EicarPayload.LongLength,
                cancellationToken: ct);
            grpcInfected.Verdict.Should().Be(ScanVerdict.Infected);

            var grpcRefClean = await grpcScanner.ScanReferenceAsync(
                new ScanReferenceRequest
                {
                    StoreName = "local-store",
                    ObjectKey = "safe.txt",
                },
                ct);
            grpcRefClean.Verdict.Should().Be(ScanVerdict.Clean);
        }
        finally
        {
            if (Directory.Exists(storeDir))
            {
                Directory.Delete(storeDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebApi_DualEngineYaraXAndClamAvLive_ExecutesBothEnginesOverRestAndGrpcAsync()
    {
        if (!clamFixture.IsEnabled)
        {
            Assert.Skip(clamFixture.SkipReason);
        }

        var ct = TestContext.Current.CancellationToken;
        var storeDir = Path.Combine(Path.GetTempPath(), $"filescan-webapi-dual-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storeDir);

        try
        {
            var httpPort = GetFreeTcpPort();
            var grpcPort = GetFreeTcpPort();
            var httpUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{httpPort}");
            var grpcUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{grpcPort}");

            await using var factory = new KestrelFileScanFactory(
                httpPort,
                grpcPort,
                storeDir,
                enabledEngines: ["yarax", "clamav"],
                extraConfig: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ClamAv:Host"] = clamFixture.Host,
                    ["ClamAv:Port"] = clamFixture.Port.ToString(CultureInfo.InvariantCulture),
                    ["ClamAv:IncludeVersionInResults"] = "true",
                });
            factory.StartServer();

            using var rawHttp = new HttpClient
            {
                BaseAddress = new Uri($"{httpUrl}/"),
            };
            var optsMonitor = new Mock<IOptionsMonitor<FileScanClientOptions>>(MockBehavior.Strict);
            optsMonitor.SetupGet(m => m.CurrentValue)
                .Returns(
                    new FileScanClientOptions
                    {
                        Url = httpUrl,
                    });
            var httpScanner = new FileScanScannerClient(rawHttp, optsMonitor.Object);

            // Both engines report healthy
            var status = await httpScanner.GetEnginesStatusAsync(ct);
            status.AllHealthy.Should().BeTrue();
            status.Engines.Should().Contain(e => string.Equals(e.EngineName, "yarax", StringComparison.Ordinal));
            status.Engines.Should().Contain(e => string.Equals(e.EngineName, "clamav", StringComparison.Ordinal));

            // ClamAV-only marker caught via REST even though YARA-X does not match it
            var clamOnlyHttp = await httpScanner.ScanBytesAsync(
                ClamAvContainerFixture.ClamOnlyPayload,
                cancellationToken: ct);
            clamOnlyHttp.Verdict.Should().Be(ScanVerdict.Infected);
            clamOnlyHttp.Engines.Should()
                .Contain(e =>
                    string.Equals(e.EngineName, "clamav", StringComparison.Ordinal)
                    && e.Verdict == ScanVerdict.Infected);

            // Clean payload unanimous across both engines via gRPC
            using var channel = GrpcChannel.ForAddress(grpcUrl);
            using var grpcScanner = new FileScanGrpcScannerClient(channel);

            var cleanGrpc = await grpcScanner.ScanBytesAsync(
                Encoding.UTF8.GetBytes("unanimously clean file"),
                cancellationToken: ct);
            cleanGrpc.Verdict.Should().Be(ScanVerdict.Clean);
            cleanGrpc.Engines.Should().HaveCount(2);
            cleanGrpc.Engines.Should().OnlyContain(e => e.Verdict == ScanVerdict.Clean);
        }
        finally
        {
            if (Directory.Exists(storeDir))
            {
                Directory.Delete(storeDir, recursive: true);
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class KestrelFileScanFactory : WebApplicationFactory<AdaskoTheBeAsT.FileScan.WebApi.Program>
    {
        private readonly int _httpPort;
        private readonly int _grpcPort;
        private readonly string _storeDir;
        private readonly string[] _enabledEngines;
        private readonly Dictionary<string, string?>? _extraConfig;

        public KestrelFileScanFactory(
            int httpPort,
            int grpcPort,
            string storeDir,
            string[] enabledEngines,
            Dictionary<string, string?>? extraConfig = null)
        {
            _httpPort = httpPort;
            _grpcPort = grpcPort;
            _storeDir = storeDir;
            _enabledEngines = enabledEngines;
            _extraConfig = extraConfig;
            UseKestrel();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("AllowedHosts", "*");
            builder.UseSetting("Authentication:Enabled", "false");
            builder.UseSetting("Https:EnableHsts", "false");
            builder.UseSetting("Https:EnableHttpsRedirection", "false");
            builder.UseSetting("RateLimiter:Enabled", "false");
            builder.UseSetting("Grpc:Enabled", "true");
            builder.UseSetting("Grpc:HttpPort", _httpPort.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Grpc:Port", _grpcPort.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Storage:FileSystem:Stores:0:StoreName", "local-store");
            builder.UseSetting("Storage:FileSystem:Stores:0:RootDirectory", _storeDir);
            builder.UseSetting("Storage:FileSystem:Stores:0:AllowDirectLocalPath", "false");

            for (var i = 0; i < _enabledEngines.Length; i++)
            {
                var idx = i.ToString(CultureInfo.InvariantCulture);
                builder.UseSetting($"FileScanEngines:Enabled:{idx}", _enabledEngines[i]);
            }

            if (_extraConfig is not null)
            {
                foreach (var kvp in _extraConfig)
                {
                    builder.UseSetting(kvp.Key, kvp.Value);
                }
            }
        }
    }
}
