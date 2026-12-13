using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.WebApi.Tests;

public sealed class WebApiProgramAndEndpointsTests
{
    [Fact]
    public async Task WebApi_FullHttpPipeline_CoversHealthScanBytesReferenceReloadOpenApiAndErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        DerivedWebApiProgram.Create().Should().NotBeNull();
        var nextScanException = (Exception?)null;
        var engineHealthy = true;

        var reloadableYaraMock = new Mock<IScanEngine>(MockBehavior.Strict);
        reloadableYaraMock.SetupGet(e => e.EngineName).Returns("yarax");
        reloadableYaraMock.SetupGet(e => e.MaximumFileBytes).Returns(1024 * 1024);
        reloadableYaraMock.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) => Task.FromResult(
                new ScanEngineHealth("yarax", engineHealthy, EngineVersion: "1.0", RulesOrDatabaseVersion: "r1")));
        reloadableYaraMock.As<IReloadableScanEngine>()
            .Setup(e => e.ReloadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: true, RulesOrDatabaseVersion: "r2"));
        reloadableYaraMock.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                It.IsAny<long?>(),
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream s,
                long? _,
                ScanEngineOptions? _,
                CancellationToken token) =>
            {
                if (nextScanException is not null)
                {
                    return Task.FromException<ScanEngineResult>(nextScanException);
                }

                return DrainStreamAsync(s, token);
            });

        var nonReloadableClamMock = new Mock<IScanEngine>(MockBehavior.Strict);
        nonReloadableClamMock.SetupGet(e => e.EngineName).Returns("clamav");
        nonReloadableClamMock.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("clamav", IsHealthy: true));

        var refScannerMock = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        refScannerMock.Setup(r => r.ScanReferenceAsync(It.IsAny<ScanReferenceRequest>(), It.IsAny<CancellationToken>()))
            .Returns((
                ScanReferenceRequest req,
                CancellationToken _) =>
            {
                if (string.Equals(req.StoreName, "missing", StringComparison.Ordinal))
                {
                    return Task.FromException<ReferenceScanResult>(new FileScanStoreNotFoundException("missing"));
                }

                if (string.Equals(req.ObjectKey, "missing.bin", StringComparison.Ordinal))
                {
                    return Task.FromException<ReferenceScanResult>(
                        new FileScanPayloadNotFoundException("s", "missing.bin"));
                }

                if (string.Equals(req.ObjectKey, "stale.bin", StringComparison.Ordinal))
                {
                    return Task.FromException<ReferenceScanResult>(
                        new FileScanPayloadVersionMismatchException("s", "stale.bin", "v1", "v2"));
                }

                return Task.FromResult(
                    new ReferenceScanResult
                    {
                        StoreName = req.StoreName,
                        ObjectKey = req.ObjectKey,
                        Verdict = ScanVerdict.Clean,
                        ScannedBytes = 10,
                    });
            });

        await using var factory = new TestWebApiFactory(
            reloadableYaraMock.Object,
            refScannerMock.Object,
            [
                new ScanEngineRegistration("yarax", _ => reloadableYaraMock.Object),
                new ScanEngineRegistration("clamav", _ => nonReloadableClamMock.Object),
            ],
            extraConfig: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OpenApi:Enabled"] = "true",
                ["OpenApi:RequireAuthorization"] = "false",
                ["ForwardedHeaders:Enabled"] = "true",
                ["Cors:Enabled"] = "true",
                ["Cors:AllowedOrigins:0"] = "https://ui.example.com",
                ["Https:EnableHsts"] = "true",
                ["Https:EnableHttpsRedirection"] = "false",
                ["FileScanWebApi:MaxJsonScanBytes"] = "64",
                ["FileScanPayloadStores:FileSystem:Placeholder"] = "legacy",
                ["Grpc:Enabled"] = "true",
            });
        using var client = factory.CreateClient();

        // 1. Health live & ready (healthy and unhealthy)
        using (var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), ct))
        {
            live.StatusCode.Should().Be(HttpStatusCode.OK);
            (await live.Content.ReadAsStringAsync(ct)).Should().Be("Healthy");
        }

        using (var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), ct))
        {
            ready.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ready.Content.ReadAsStringAsync(ct)).Should().Be("Healthy");
        }

        engineHealthy = false;
        using (var unready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), ct))
        {
            unready.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await unready.Content.ReadAsStringAsync(ct)).Should().Be("Unhealthy");
        }

        engineHealthy = true;

        // 2. OpenAPI document includes Bearer security scheme
        using (var openApi = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), ct))
        {
            openApi.StatusCode.Should().Be(HttpStatusCode.OK);
            var doc = await openApi.Content.ReadAsStringAsync(ct);
            doc.Should().Contain("Bearer");
        }

        // 3. GET /api/v1/filescan/engines/status (+ ApiNoCache + CorrelationId)
        using (var statusReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/filescan/engines/status"))
        {
            statusReq.Headers.Add(FileScanAuthConstants.CorrelationIdHeaderName, "corr-test-1");
            using var statusResp = await client.SendAsync(statusReq, ct);
            statusResp.StatusCode.Should().Be(HttpStatusCode.OK);
            statusResp.Headers.GetValues(FileScanAuthConstants.CorrelationIdHeaderName).Should().Contain("corr-test-1");
            statusResp.Headers.CacheControl.Should().NotBeNull();
            statusResp.Headers.CacheControl.NoStore.Should().BeTrue();
        }

        // 4. POST /api/v1/filescan/scan (valid without query opts, valid with query opts, invalid query opts, wrong CT, domain 503, fallback 500)
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan", UriKind.Relative), content, ct);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await client.PostAsync(
                new Uri(
                    "/api/v1/filescan/scan?includeTags=true&includeMetadata=true&includePatterns=true&fastScan=false&timeoutSeconds=15&maxMatchesPerPattern=10",
                    UriKind.Relative),
                content,
                ct);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await client.PostAsync(
                new Uri("/api/v1/filescan/scan?timeoutSeconds=9999", UriKind.Relative),
                content,
                ct);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var problem = await resp.Content.ReadAsStringAsync(ct);
            problem.Should().Contain("traceId").And.Contain("correlationId");
        }

        using (var wrongCt = new StringContent("hello", Encoding.UTF8, "text/plain"))
        using (var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan", UriKind.Relative), wrongCt, ct))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        }

        nextScanException = new FileScanStagingBusyException("spool full");
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan", UriKind.Relative), content, ct);
            resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }

        nextScanException = new InvalidOperationException("unexpected failure");
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan", UriKind.Relative), content, ct);
            resp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }

        nextScanException = null;

        // 5. POST /api/v1/filescan/scan/bytes (valid, oversized > 64 bytes -> 413, invalid opts -> 400, unknown JSON prop -> 400)
        using (var json = new StringContent(
                   JsonSerializer.Serialize(
                       new ScanBytesRequest
                       {
                           Data = [1, 2, 3],
                       },
                       FileScanJsonSerializerContext.Default.ScanBytesRequest),
                   Encoding.UTF8,
                   "application/json"))
        using (var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan/bytes", UriKind.Relative), json, ct))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var json = new StringContent(
                   JsonSerializer.Serialize(
                       new ScanBytesRequest
                       {
                           Data = new byte[100],
                       },
                       FileScanJsonSerializerContext.Default.ScanBytesRequest),
                   Encoding.UTF8,
                   "application/json"))
        using (var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan/bytes", UriKind.Relative), json, ct))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        using (var json = new StringContent(
                   JsonSerializer.Serialize(
                       new ScanBytesRequest
                       {
                           Data = [1],
                           Options = new ScanEngineOptions
                           {
                               TimeoutSeconds = -5,
                           },
                       },
                       FileScanJsonSerializerContext.Default.ScanBytesRequest),
                   Encoding.UTF8,
                   "application/json"))
        using (var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan/bytes", UriKind.Relative), json, ct))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var badJson = new StringContent(
                   "{\"data\":\"AQ==\",\"unknownProp\":1}",
                   Encoding.UTF8,
                   "application/json"))
        using (var resp = await client.PostAsync(new Uri("/api/v1/filescan/scan/bytes", UriKind.Relative), badJson, ct))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 6. POST /api/v1/filescan/scan/reference (valid, invalid opts, 400 missing store, 404 not found, 409 version mismatch)
        foreach (var (req, expected) in new[]
                 {
                     (new ScanReferenceRequest
                     {
                         StoreName = "s",
                         ObjectKey = "ok.bin",
                     }, HttpStatusCode.OK),
                     (new ScanReferenceRequest
                     {
                         StoreName = "s",
                         ObjectKey = "ok.bin",
                         Options = new ScanEngineOptions
                         {
                             TimeoutSeconds = 0,
                         },
                     }, HttpStatusCode.BadRequest),
                     (new ScanReferenceRequest
                     {
                         StoreName = "missing",
                         ObjectKey = "ok.bin",
                     }, HttpStatusCode.BadRequest),
                     (new ScanReferenceRequest
                     {
                         StoreName = "s",
                         ObjectKey = "missing.bin",
                     }, HttpStatusCode.NotFound),
                     (new ScanReferenceRequest
                     {
                         StoreName = "s",
                         ObjectKey = "stale.bin",
                     }, HttpStatusCode.Conflict),
                 })
        {
            using var json = new StringContent(
                JsonSerializer.Serialize(req, FileScanJsonSerializerContext.Default.ScanReferenceRequest),
                Encoding.UTF8,
                "application/json");
            using var resp = await client.PostAsync(
                new Uri("/api/v1/filescan/scan/reference", UriKind.Relative),
                json,
                ct);
            resp.StatusCode.Should().Be(expected);
        }

        // 7. Admin reload endpoints: yarax reloadable -> 200, clamav non-reloadable -> 409
        using (var yaraReload = await client.PostAsync(
                   new Uri("/api/v1/filescan/engines/yarax/reload", UriKind.Relative),
                   content: null,
                   ct))
        {
            yaraReload.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var clamReload = await client.PostAsync(
                   new Uri("/api/v1/filescan/engines/clamav/reload", UriKind.Relative),
                   content: null,
                   ct))
        {
            clamReload.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
    }

    [Fact]
    public async Task WebApi_RateLimitingAuthAndInactiveReloadReturn429_401_409Async()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.EngineName).Returns("yarax-remote");
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        engineMock.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("yarax-remote", IsHealthy: true));

        var refScannerMock = new Mock<IReferenceScannerService>(MockBehavior.Strict);

        // 1. Rate limiting triggered -> 429 with Retry-After + inactive engine reload -> 409
        // Also exercises OpenApi:Enabled=false, Https:EnableHttpsRedirection=true, and FileScanEngines:Enabled=yarax wiring
        await using (var rateFactory = new TestWebApiFactory(
                         engineMock.Object,
                         refScannerMock.Object,
                         [new ScanEngineRegistration("yarax-remote", _ => engineMock.Object)],
                         extraConfig: new Dictionary<string, string?>(StringComparer.Ordinal)
                         {
                             ["FileScanEngines:Enabled:0"] = "yarax",
                             ["YaraXConfiguration:AllowEmptyRules"] = "true",
                             ["OpenApi:Enabled"] = "false",
                             ["Https:EnableHttpsRedirection"] = "true",
                             ["RateLimiter:Enabled"] = "true",
                             ["RateLimiter:Scan:PermitLimit"] = "1",
                             ["RateLimiter:Scan:WindowSeconds"] = "60",
                             ["RateLimiter:Scan:ConcurrencyLimit"] = "1",
                             ["RateLimiter:Scan:QueueLimit"] = "0",
                             ["RateLimiter:Admin:PermitLimit"] = "2",
                         }))
        {
            using var client = rateFactory.CreateClient(
                new WebApplicationFactoryClientOptions
                {
                    BaseAddress = new Uri("https://localhost"),
                });
            using var first = await client.GetAsync(new Uri("/api/v1/filescan/engines/status", UriKind.Relative), ct);
            first.StatusCode.Should().Be(HttpStatusCode.OK);

            using var second = await client.GetAsync(new Uri("/api/v1/filescan/engines/status", UriKind.Relative), ct);
            second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            second.Headers.Contains("Retry-After").Should().BeTrue();

            using var missingYaraReload = await client.PostAsync(
                new Uri("/api/v1/filescan/engines/yarax/reload", UriKind.Relative),
                content: null,
                ct);
            missingYaraReload.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        // 2. Authentication + TokenBlacklist enabled -> unauthenticated request gets 401
        await using (var authFactory = new TestWebApiFactory(
                         engineMock.Object,
                         refScannerMock.Object,
                         [new ScanEngineRegistration("yarax-remote", _ => engineMock.Object)],
                         extraConfig: new Dictionary<string, string?>(StringComparer.Ordinal)
                         {
                             ["Authentication:Enabled"] = "true",
                             ["Authentication:EnableTokenBlacklist"] = "true",
                             ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
                             ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
                             ["OpenApi:Enabled"] = "true",
                             ["OpenApi:RequireAuthorization"] = "true",
                         },
                         environmentName: Environments.Production))
        {
            using var client = authFactory.CreateClient();
            using var unauthResp = await client.GetAsync(
                new Uri("/api/v1/filescan/engines/status", UriKind.Relative),
                ct);
            unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private static async Task<ScanEngineResult> DrainStreamAsync(
        Stream stream,
        CancellationToken ct)
    {
        await using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return new ScanEngineResult(
            EngineName: "yarax",
            Verdict: ScanVerdict.Clean,
            ScannedBytes: ms.Length,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: "r1",
            Findings: [],
            FailureCode: ScanFailureCode.None,
            Duration: TimeSpan.FromMilliseconds(1));
    }

    private sealed class DerivedWebApiProgram : Program
    {
        public static DerivedWebApiProgram Create() => new();
    }

    private sealed class TestWebApiFactory(
        IScanEngine scanEngine,
        IReferenceScannerService referenceScanner,
        IReadOnlyList<ScanEngineRegistration> registrations,
        IDictionary<string, string?>? extraConfig = null,
        string? environmentName = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environmentName ?? Environments.Development);

            var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["AllowedHosts"] = "*",
                ["Authentication:Enabled"] = "false",
                ["Https:EnableHsts"] = "false",
                ["Https:EnableHttpsRedirection"] = "false",
                ["RateLimiter:Enabled"] = "false",
                ["OpenTelemetry:Enabled"] = "false",
                ["Grpc:Enabled"] = "false",
                ["FileScanEngines:Enabled:0"] = "yarax-remote",
                ["FileScan:Engines:YaraXRemote:Endpoint"] = "http://127.0.0.1:5001",
            };
            if (extraConfig is not null)
            {
                foreach (var pair in extraConfig)
                {
                    settings[pair.Key] = pair.Value;
                }
            }

            foreach (var pair in settings)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }

            builder.ConfigureAppConfiguration((
                _,
                config) => config.AddInMemoryCollection(settings));

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IScanEngine>();
                services.RemoveAll<IReferenceScannerService>();
                services.RemoveAll<ScanEngineRegistration>();
                services.AddSingleton(scanEngine);
                services.AddSingleton(referenceScanner);
                foreach (var reg in registrations)
                {
                    services.AddSingleton(reg);
                }
            });
        }
    }
}
