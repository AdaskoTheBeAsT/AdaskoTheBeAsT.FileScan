using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Client.Http;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.Internal;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Clients.Test;

public sealed class FileScanClientsTests
{
    [Fact]
    public async Task FileScanHttpClient_ScanBytesStreamReferenceAndStatusWorkAndLeaveCallerStreamOpenAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var requests = new List<HttpRequestMessage>();

        using var handler = new StubHandler(async (
            req,
            token) =>
        {
            requests.Add(req);
            var path = req.RequestUri!.PathAndQuery;
            if (path.EndsWith("engines/status", StringComparison.Ordinal))
            {
                var status = new EnginesStatusResponse
                {
                    CheckedAtUtc = new DateTimeOffset(2026, 4, 18, 12, 0, 0, TimeSpan.Zero),
                    Engines = [new ScanEngineHealth("yarax", IsHealthy: true, "1.1.0", "5")],
                };
                return JsonResponse(status, FileScanJsonSerializerContext.Default.EnginesStatusResponse);
            }

            if (path.Contains("scan/reference", StringComparison.Ordinal))
            {
                var refRes = new ReferenceScanResult
                {
                    StoreName = "s3",
                    ObjectKey = "a.bin",
                    ScannedBytes = 10,
                    Verdict = ScanVerdict.Clean,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                };
                return JsonResponse(refRes, FileScanJsonSerializerContext.Default.ReferenceScanResult);
            }

            if (req.Content is not null)
            {
                _ = await req.Content.ReadAsByteArrayAsync(token);
            }

            var scanRes = new ScanResponse
            {
                Verdict = ScanVerdict.Clean,
                ScannedBytes = 5,
                DurationMilliseconds = 1.2,
                Engines = [new ScanEngineResult("yarax", ScanVerdict.Clean, 5, "1.1.0", "5", [])],
            };
            return JsonResponse(scanRes, FileScanJsonSerializerContext.Default.ScanResponse);
        });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://filescan.local/"),
        };
        var optsMonitor = new Mock<IOptionsMonitor<FileScanClientOptions>>(MockBehavior.Strict);
        optsMonitor.SetupGet(m => m.CurrentValue)
            .Returns(
                new FileScanClientOptions
                {
                    Url = "https://filescan.local",
                });
        var sut = new FileScanScannerClient(httpClient, optsMonitor.Object);

        var statusResult = await sut.GetEnginesStatusAsync(ct);
        statusResult.AllHealthy.Should().BeTrue();
        statusResult.Engines.Should()
            .ContainSingle(e => string.Equals(e.EngineName, "yarax", StringComparison.Ordinal));

        var bytesResult = await sut.ScanBytesAsync(
            new byte[]
            {
                1,
                2,
                3,
                4,
                5,
            },
            cancellationToken: ct);
        bytesResult.Verdict.Should().Be(ScanVerdict.Clean);

        await using var stream = new MemoryStream([1, 2, 3, 4, 5]);
        var streamResult = await sut.ScanStreamAsync(
            stream,
            expectedLength: 5,
            options: new ScanEngineOptions
            {
                TimeoutSeconds = 10,
                FastScan = true,
            },
            cancellationToken: ct);
        streamResult.Verdict.Should().Be(ScanVerdict.Clean);
        stream.CanRead.Should().BeTrue(); // NonDisposingStreamContent must leave caller stream open.

        var refResult = await sut.ScanReferenceAsync(
            new ScanReferenceRequest
            {
                StoreName = "s3",
                ObjectKey = "a.bin",
            },
            ct);
        refResult.Verdict.Should().Be(ScanVerdict.Clean);
        requests.Should().HaveCount(4);
    }

    [Fact]
    public void GrpcContractMapper_RoundTripsAllContractTypesAccurately()
    {
        var scanOptions = new ScanEngineOptions
        {
            TimeoutSeconds = 45,
            IncludeTags = true,
            IncludeMetadata = false,
            IncludePatterns = true,
            FastScan = true,
            MaxMatchesPerPattern = 12,
            EngineParameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["k"] = "v",
            },
        };
        var optsBack = FileScanGrpcContractMapper.FromProto(FileScanGrpcContractMapper.ToProto(scanOptions));
        optsBack.Should().NotBeNull();
        optsBack.TimeoutSeconds.Should().Be(45);
        optsBack.IncludeMetadata.Should().BeFalse();
        optsBack.EngineParameters!["k"].Should().Be("v");

        var scanResp = new ScanResponse
        {
            Verdict = ScanVerdict.Infected,
            ScannedBytes = 68,
            DurationMilliseconds = 4.5,
            FailureCode = ScanFailureCode.None,
            Engines =
            [
                new ScanEngineResult(
                    "clamav",
                    ScanVerdict.Infected,
                    68,
                    "1.4.2",
                    "27841",
                    [
                        new ScanFinding(
                            "clamav",
                            "EICAR",
                            "ns",
                            ["t1"],
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["m"] = "v",
                            }),
                    ],
                    Duration: TimeSpan.FromMilliseconds(4.5)),
            ],
        };
        var respBack = FileScanGrpcContractMapper.FromProto(FileScanGrpcContractMapper.ToProto(scanResp));
        respBack.Verdict.Should().Be(ScanVerdict.Infected);
        respBack.Engines.Should().ContainSingle();
        respBack.Engines[0]
            .Findings.Should()
            .ContainSingle(f => string.Equals(f.Identifier, "EICAR", StringComparison.Ordinal)
                                && string.Equals(f.Namespace, "ns", StringComparison.Ordinal));

        var status = new EnginesStatusResponse
        {
            CheckedAtUtc = new DateTimeOffset(2026, 4, 18, 12, 0, 0, TimeSpan.Zero),
            Engines =
            [
                new ScanEngineHealth(
                    "yarax",
                    IsHealthy: true,
                    "1.1.0",
                    "19",
                    "ok",
                    new DateTimeOffset(2026, 4, 18, 12, 0, 0, TimeSpan.Zero)),
            ],
        };
        var statusBack = FileScanGrpcContractMapper.FromProto(FileScanGrpcContractMapper.ToProto(status));
        statusBack.AllHealthy.Should().BeTrue();
        statusBack.Engines[0].RulesOrDatabaseVersion.Should().Be("19");
    }

    private static HttpResponseMessage JsonResponse<T>(
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(payload, typeInfo);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder is not null
                ? responder(request, cancellationToken)
                : throw new InvalidOperationException("StubHandler responder was null.");
    }
}
