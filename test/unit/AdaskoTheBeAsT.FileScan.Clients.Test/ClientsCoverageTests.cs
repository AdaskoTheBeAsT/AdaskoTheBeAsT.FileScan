using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Client.Grpc;
using AdaskoTheBeAsT.FileScan.Client.Http;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.Internal;
using AdaskoTheBeAsT.FileScan.Grpc.V1;
using AwesomeAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Clients.Test;

public sealed class ClientsCoverageTests
{
    [Fact]
    public void HttpClientAuthOptions_ResolveAuthorityUri_CoversAllBranches()
    {
        var withAuth = new FileScanClientAuthenticationOptions
        {
            Authority = " https://login.example.com/t1 ",
        };
        withAuth.ResolveAuthorityUri().Should().Be(new Uri("https://login.example.com/t1"));

        var withTenant = new FileScanClientAuthenticationOptions
        {
            TenantId = " my-tenant ",
        };
        withTenant.ResolveAuthorityUri().Should().Be(new Uri("https://login.microsoftonline.com/my-tenant"));

        var empty = new FileScanClientAuthenticationOptions();
        ((Action)(() => _ = empty.ResolveAuthorityUri())).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task HttpClientDiPipeline_ExercisesBearerTokenHandlerRetryPredicateAndNonDisposingStreamContentAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var attempts = 0;
        var observedAuthHeaders = new List<string?>();
        var nextStatus = HttpStatusCode.OK;

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder = async (
            req,
            token) =>
        {
            attempts++;
            observedAuthHeaders.Add(req.Headers.Authorization?.ToString());

            if (req.Content is not null)
            {
                _ = await req.Content.ReadAsByteArrayAsync(token);
            }

            if (nextStatus == HttpStatusCode.ServiceUnavailable)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("engines/status", StringComparison.Ordinal))
            {
                var status = new Contracts.EnginesStatusResponse
                {
                    CheckedAtUtc = DateTimeOffset.UtcNow,
                    Engines = [new ScanEngineHealth("yarax", IsHealthy: true)],
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(status, FileScanJsonSerializerContext.Default.EnginesStatusResponse),
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            var scanResp = new Contracts.ScanResponse
            {
                Verdict = ScanVerdict.Clean,
                ScannedBytes = 3,
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(scanResp, FileScanJsonSerializerContext.Default.ScanResponse),
                    Encoding.UTF8,
                    "application/json"),
            };
        };

        var services = new ServiceCollection();
        services.AddFileScanHttpClient(
            o =>
            {
                o.Url = "https://filescan.local";
                o.Timeout = TimeSpan.FromSeconds(10);
                o.MaxRetryableContentBytes = 100;
                o.Authentication.Enabled = true;
                o.Authentication.StaticBearerToken = "static-bearer";
            },
            r =>
            {
                r.Retry.MaxRetryAttempts = 1;
                r.Retry.Delay = TimeSpan.FromMilliseconds(5);
                r.Retry.UseJitter = false;
            });
        services.AddHttpClient<IFileScanScannerClient, FileScanScannerClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(responder));

        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<IFileScanScannerClient>();

        attempts = 0;
        nextStatus = HttpStatusCode.ServiceUnavailable;
        Func<Task<Contracts.EnginesStatusResponse>> retriedAct = async () => await client.GetEnginesStatusAsync(ct);
        await retriedAct.Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(2);
        observedAuthHeaders.Should().AllBe("Bearer static-bearer");

        attempts = 0;
        Func<Task<Contracts.ScanResponse>> largeBytesAct =
            async () => await client.ScanBytesAsync(new byte[256], cancellationToken: ct);
        await largeBytesAct.Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(1);

        // 3. POST ScanStreamAsync (AllowRetryKey = false & NonDisposingStreamContent) does NOT retry
        attempts = 0;
        await using (var s = new MemoryStream([1, 2, 3]))
        {
            Func<Task<Contracts.ScanResponse>> streamFailAct = async () =>
                await client.ScanStreamAsync(s, 3, options: null, ct);
            await streamFailAct.Should().ThrowAsync<HttpRequestException>();
            attempts.Should().Be(1);
        }

        // 4. NonDisposingStreamContent: seekable (offset > 0), non-seekable, too long, too short
        nextStatus = HttpStatusCode.OK;
        await using (var seekable = new MemoryStream([1, 2, 3, 4, 5])
                     {
                         Position = 2,
                     })
        {
            (await client.ScanStreamAsync(seekable, expectedLength: null, options: null, ct)).Verdict.Should()
                .Be(ScanVerdict.Clean);
        }

        await using (var nonSeekable = new NonSeekableStream([9, 8, 7]))
        {
            (await client.ScanStreamAsync(nonSeekable, expectedLength: null, options: null, ct)).Verdict.Should()
                .Be(ScanVerdict.Clean);
        }

        await using (var tooLong = new MemoryStream([1, 2, 3, 4]))
        {
            Func<Task<Contracts.ScanResponse>> overAct = async () =>
                await client.ScanStreamAsync(tooLong, expectedLength: 2, options: null, ct);
            await overAct.Should().ThrowAsync<InvalidDataException>();
        }

        await using (var tooShort = new MemoryStream([1, 2]))
        {
            Func<Task<Contracts.ScanResponse>> underAct = async () =>
                await client.ScanStreamAsync(tooShort, expectedLength: 5, options: null, ct);
            await underAct.Should().ThrowAsync<InvalidDataException>();
        }

        // 4b. Direct check of NonDisposingStreamContent(Stream, TransportContext?) overload & FileScanHttpRequestOptions(null)
        var httpAsm = typeof(FileScanScannerClient).Assembly;
        var retryOptsType = httpAsm.GetType("AdaskoTheBeAsT.FileScan.Client.Http.FileScanHttpRequestOptions")!;
        var canRetryMethod = retryOptsType.GetMethod("CanSafelyRetry", BindingFlags.Static | BindingFlags.Public)!;
        ((bool)canRetryMethod.Invoke(null, [null, 100L])!).Should().BeFalse();

        var streamContentType = httpAsm.GetType("AdaskoTheBeAsT.FileScan.Client.Http.NonDisposingStreamContent")!;
        await using (var src = new MemoryStream([11, 22, 33]))
        await using (var dst = new MemoryStream())
        using (var content = (HttpContent)Activator.CreateInstance(streamContentType, src, 3L)!)
        {
            var legacySerialize = streamContentType.GetMethod(
                "SerializeToStreamAsync",
                BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(Stream), typeof(TransportContext)])!;
            await (Task)legacySerialize.Invoke(content, [dst, null])!;
            dst.ToArray().Should().Equal(11, 22, 33);
        }

        // 5. Auth disabled -> no Authorization header added by FileScanBearerTokenHandler
        var noAuthServices = new ServiceCollection();
        noAuthServices.AddFileScanHttpClient(o => o.Url = "https://filescan.local");
        noAuthServices.AddHttpClient<IFileScanScannerClient, FileScanScannerClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(responder));
        await using var spNoAuth = noAuthServices.BuildServiceProvider();
        observedAuthHeaders.Clear();
        (await spNoAuth.GetRequiredService<IFileScanScannerClient>().GetEnginesStatusAsync(ct)).AllHealthy.Should()
            .BeTrue();
        observedAuthHeaders.Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact]
    public async Task HttpTokenProvider_CoversAllAuthBranchesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        ((Action)(() => _ = new FileScanEntraTokenProvider(null!))).Should().Throw<ArgumentNullException>();

        var opts = new FileScanClientOptions();
        var monitor = new Mock<IOptionsMonitor<FileScanClientOptions>>(MockBehavior.Strict);
        monitor.SetupGet(m => m.CurrentValue).Returns(() => opts);

        var provider = new FileScanEntraTokenProvider(monitor.Object);

        (await provider.GetAccessTokenAsync(ct)).Should().BeNull();

        opts.Authentication.Enabled = true;
        opts.Authentication.StaticBearerToken = "  my-token  ";
        (await provider.GetAccessTokenAsync(ct)).Should().Be("my-token");

        opts.Authentication.StaticBearerToken = null;
        opts.Authentication.Scope = " ";
        var noScopeAct = () => provider.GetAccessTokenAsync(ct);
        await noScopeAct.Should().ThrowAsync<InvalidOperationException>();

        opts.Authentication.Scope = "api://filescan/.default";
        var noCredsAct = () => provider.GetAccessTokenAsync(ct);
        await noCredsAct.Should().ThrowAsync<InvalidOperationException>();

        opts.Authentication.ClientId = Guid.NewGuid().ToString("D");
        opts.Authentication.ClientSecret = "secret";
        opts.Authentication.TenantId = Guid.NewGuid().ToString("D");
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> clientCredAct = async () => await provider.GetAccessTokenAsync(cancelled.Token);
            await clientCredAct.Should().ThrowAsync<Exception>();
        }

        // Second call hits cached confidential client branch
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> cachedAct = async () => await provider.GetAccessTokenAsync(cancelled.Token);
            await cachedAct.Should().ThrowAsync<Exception>();
        }

        opts.Authentication.UseManagedIdentity = true;
        opts.Authentication.ManagedIdentityClientId = "  mi-id  ";
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> miAct = async () => await provider.GetAccessTokenAsync(cancelled.Token);
            await miAct.Should().ThrowAsync<Exception>();
        }
    }

    [Fact]
    public async Task FileScanHttpScannerClientAndDi_CoverErrorsNullJsonQueryOptionsAndConfigOverloadsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var currentOptions = new FileScanClientOptions
        {
            Url = string.Empty,
        };
        var monitor = new Mock<IOptionsMonitor<FileScanClientOptions>>(MockBehavior.Strict);
        monitor.SetupGet(m => m.CurrentValue).Returns(() => currentOptions);

        string? lastQuery = null;
        var nextStatus = HttpStatusCode.OK;
        var nextBody = "null";

        using (var handler = new DelegateHandler((
                   req,
                   _) =>
               {
                   lastQuery = req.RequestUri!.Query;
                   return Task.FromResult(
                       new HttpResponseMessage(nextStatus)
                       {
                           Content = new StringContent(nextBody, Encoding.UTF8, "application/json"),
                       });
               }))
        using (var noBaseClient = new HttpClient(handler))
        {
            var client = new FileScanScannerClient(noBaseClient, monitor.Object);
            Func<Task<Contracts.EnginesStatusResponse>> noUrlAct = async () => await client.GetEnginesStatusAsync(ct);
            await noUrlAct.Should().ThrowAsync<InvalidOperationException>();

            currentOptions.Url = "https://filescan.local/";

            Func<Task<Contracts.EnginesStatusResponse>> nullStatusAct = async () =>
                await client.GetEnginesStatusAsync(ct);
            await nullStatusAct.Should().ThrowAsync<InvalidOperationException>();

            Func<Task<Contracts.ScanResponse>> nullBytesAct = async () => await client.ScanBytesAsync(
                new byte[]
                {
                    1,
                },
                cancellationToken: ct);
            await nullBytesAct.Should().ThrowAsync<InvalidOperationException>();

            await using (var s = new MemoryStream([1]))
            {
                Func<Task<Contracts.ScanResponse>> nullStreamAct = async () =>
                    await client.ScanStreamAsync(
                        s,
                        1,
                        new ScanEngineOptions
                        {
                            TimeoutSeconds = 12,
                            IncludeTags = true,
                            IncludeMetadata = false,
                            IncludePatterns = true,
                            FastScan = false,
                            MaxMatchesPerPattern = 3,
                        },
                        ct);
                await nullStreamAct.Should().ThrowAsync<InvalidOperationException>();
                lastQuery.Should()
                    .Contain("timeoutSeconds=12")
                    .And.Contain("includeTags=true")
                    .And.Contain("includeMetadata=false")
                    .And.Contain("includePatterns=true")
                    .And.Contain("fastScan=false")
                    .And.Contain("maxMatchesPerPattern=3");
            }

            await using (var s2 = new MemoryStream([1]))
            {
                Func<Task<Contracts.ScanResponse>> emptyOptsAct = async () =>
                    await client.ScanStreamAsync(s2, 1, new ScanEngineOptions(), ct);
                await emptyOptsAct.Should().ThrowAsync<InvalidOperationException>();
                lastQuery.Should().BeEmpty();
            }

            Func<Task<ReferenceScanResult>> nullRefAct = async () =>
                await client.ScanReferenceAsync(
                    new Contracts.ScanReferenceRequest
                    {
                        StoreName = "s",
                        ObjectKey = "k",
                    },
                    ct);
            await nullRefAct.Should().ThrowAsync<InvalidOperationException>();

            nextStatus = HttpStatusCode.BadGateway;
            nextBody = string.Empty;
            Func<Task<Contracts.EnginesStatusResponse>>
                emptyErrAct = async () => await client.GetEnginesStatusAsync(ct);
            (await emptyErrAct.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("502");

            nextBody = "upstream error";
            Func<Task<Contracts.EnginesStatusResponse>> bodyErrAct = async () => await client.GetEnginesStatusAsync(ct);
            (await bodyErrAct.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should()
                .Contain("upstream error");
        }

        // DI extensions: named section, direct IConfigurationSection, invalid URI
        var cfg1 = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanClient:Url"] = "https://filescan.example.com",
                    ["FileScanClient:Timeout"] = "00:00:30",
                })
            .Build();
        var svc1 = new ServiceCollection();
        svc1.AddFileScanHttpClient(cfg1, r => r.Retry.MaxRetryAttempts = 2);
        await using (var sp1 = svc1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IFileScanScannerClient>().Should().NotBeNull();
        }

        var cfg2 = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Url"] = "http://localhost:8080",
                })
            .Build();
        var svc2 = new ServiceCollection();
        svc2.AddFileScanHttpClient(cfg2.GetSection("Custom"));
        await using (var sp2 = svc2.BuildServiceProvider())
        {
            sp2.GetRequiredService<IFileScanScannerClient>().Should().NotBeNull();
        }

        var svcBadUrl = new ServiceCollection();
        svcBadUrl.AddFileScanHttpClient(o => o.Url = "ftp://invalid-scheme.local");
        await using var spBad = svcBadUrl.BuildServiceProvider();
        ((Action)(() => _ = spBad.GetRequiredService<IFileScanScannerClient>())).Should()
            .Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task GrpcClientAuthMapperAndEndToEndCalls_CoverRetryStreamingErrorsAndDiAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        var auth1 = new FileScanGrpcClientAuthenticationOptions
        {
            Authority = "https://auth.local/t",
        };
        auth1.ResolveAuthorityUri().Should().Be(new Uri("https://auth.local/t"));
        var auth2 = new FileScanGrpcClientAuthenticationOptions
        {
            TenantId = "t-2",
        };
        auth2.ResolveAuthorityUri().Should().Be(new Uri("https://login.microsoftonline.com/t-2"));
        ((Action)(() => _ = new FileScanGrpcClientAuthenticationOptions().ResolveAuthorityUri())).Should()
            .Throw<InvalidOperationException>();

        var grpcOpts = new FileScanGrpcClientOptions();
        var grpcMonitor = new Mock<IOptionsMonitor<FileScanGrpcClientOptions>>(MockBehavior.Strict);
        grpcMonitor.SetupGet(m => m.CurrentValue).Returns(() => grpcOpts);
        var grpcTokenProvider = new FileScanGrpcEntraTokenProvider(grpcMonitor.Object);
        (await grpcTokenProvider.GetAccessTokenAsync(ct)).Should().BeNull();

        grpcOpts.Authentication.Enabled = true;
        grpcOpts.Authentication.StaticBearerToken = " grpc-tok ";
        (await grpcTokenProvider.GetAccessTokenAsync(ct)).Should().Be("grpc-tok");

        grpcOpts.Authentication.StaticBearerToken = null;
        var noScopeAct = () => grpcTokenProvider.GetAccessTokenAsync(ct);
        await noScopeAct.Should().ThrowAsync<InvalidOperationException>();

        grpcOpts.Authentication.Scope = "api://grpc/.default";
        var noCredsAct = () => grpcTokenProvider.GetAccessTokenAsync(ct);
        await noCredsAct.Should().ThrowAsync<InvalidOperationException>();

        grpcOpts.Authentication.ClientId = Guid.NewGuid().ToString("D");
        grpcOpts.Authentication.ClientSecret = "sec";
        grpcOpts.Authentication.TenantId = Guid.NewGuid().ToString("D");
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> ccAct = async () => await grpcTokenProvider.GetAccessTokenAsync(cancelled.Token);
            await ccAct.Should().ThrowAsync<Exception>();
        }

        // Cached confidential client branch
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> ccCachedAct = async () => await grpcTokenProvider.GetAccessTokenAsync(cancelled.Token);
            await ccCachedAct.Should().ThrowAsync<Exception>();
        }

        grpcOpts.Authentication.UseManagedIdentity = true;
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Func<Task<string?>> miAct = async () => await grpcTokenProvider.GetAccessTokenAsync(cancelled.Token);
            await miAct.Should().ThrowAsync<Exception>();
        }

        // Complete FileScanGrpcContractMapper coverage
        FileScanGrpcContractMapper.ToProto((ScanEngineOptions?)null).Should().BeNull();
        FileScanGrpcContractMapper.FromProto((ScanOptions?)null).Should().BeNull();

        var refReq = new Contracts.ScanReferenceRequest
        {
            StoreName = "s3",
            ObjectKey = "a/b.bin",
            ExpectedVersion = "v1",
            ExpectedLength = 42,
            Options = new ScanEngineOptions
            {
                TimeoutSeconds = 5,
            },
        };
        var refReqBack = FileScanGrpcContractMapper.FromProto(FileScanGrpcContractMapper.ToProto(refReq));
        refReqBack.ExpectedVersion.Should().Be("v1");
        refReqBack.ExpectedLength.Should().Be(42);

        var refRes = new ReferenceScanResult
        {
            StoreName = "s3",
            ObjectKey = "a/b.bin",
            ScannedVersion = "v1",
            ScannedBytes = 42,
            Verdict = ScanVerdict.Failed,
            FailureCode = ScanFailureCode.ScanError,
            ErrorMessage = "err",
            CompletedAtUtc = new DateTimeOffset(2026, 4, 18, 12, 0, 0, TimeSpan.Zero),
            Engines =
            [
                new ScanEngineResult(
                    "e1",
                    ScanVerdict.Failed,
                    42,
                    EngineVersion: null,
                    RulesOrDatabaseVersion: null,
                    [],
                    ScanFailureCode.ScanError,
                    ErrorMessage: "boom"),
            ],
        };
        var refProto = FileScanGrpcContractMapper.ToProto(refRes);
        refProto.CompletedAtUtc = "not-a-timestamp";
        var refResBack = FileScanGrpcContractMapper.FromProto(refProto);
        refResBack.ErrorMessage.Should().Be("err");
        refResBack.ScannedVersion.Should().Be("v1");
        refResBack.Engines[0].ErrorMessage.Should().Be("boom");

        var errScanResp = new Contracts.ScanResponse
        {
            Verdict = ScanVerdict.Failed,
            ErrorMessage = "fail",
        };
        FileScanGrpcContractMapper.FromProto(FileScanGrpcContractMapper.ToProto(errScanResp))
            .ErrorMessage.Should()
            .Be("fail");

        // End-to-end FileScanGrpcScannerClient via fake HTTP/2 gRPC handler (including retry on Unavailable!)
        var enginesStatusAttempts = 0;
        string? capturedAuth = null;
        using (var grpcHandler = new FakeGrpcHttpHandler(async (
                   path,
                   headers,
                   body,
                   token) =>
               {
                   capturedAuth = headers.Authorization?.ToString();
                   if (path.EndsWith("/GetEnginesStatus", StringComparison.Ordinal))
                   {
                       if (++enginesStatusAttempts == 1)
                       {
                           return FakeGrpcHttpHandler.GrpcStatusOnly(StatusCode.Unavailable, "try again");
                       }

                       var reply = FileScanGrpcContractMapper.ToProto(
                           new Contracts.EnginesStatusResponse
                           {
                               CheckedAtUtc = DateTimeOffset.UtcNow,
                               Engines = [new ScanEngineHealth("yarax", IsHealthy: true, "1.0", "10")],
                           });
                       return FakeGrpcHttpHandler.GrpcOk(reply);
                   }

                   if (path.EndsWith("/ScanBytes", StringComparison.Ordinal))
                   {
                       var reply = FileScanGrpcContractMapper.ToProto(
                           new Contracts.ScanResponse
                           {
                               Verdict = ScanVerdict.Clean,
                               ScannedBytes = 3,
                           });
                       return FakeGrpcHttpHandler.GrpcOk(reply);
                   }

                   if (path.EndsWith("/ScanReference", StringComparison.Ordinal))
                   {
                       var reply = FileScanGrpcContractMapper.ToProto(
                           new ReferenceScanResult
                           {
                               StoreName = "s3",
                               ObjectKey = "k",
                               Verdict = ScanVerdict.Clean,
                               ScannedBytes = 10,
                               CompletedAtUtc = DateTimeOffset.UtcNow,
                           });
                       return FakeGrpcHttpHandler.GrpcOk(reply);
                   }

                   if (path.EndsWith("/ScanStream", StringComparison.Ordinal))
                   {
                       _ = await body.ReadAsByteArrayAsync(token);
                       var reply = FileScanGrpcContractMapper.ToProto(
                           new Contracts.ScanResponse
                           {
                               Verdict = ScanVerdict.Clean,
                               ScannedBytes = 5,
                           });
                       return FakeGrpcHttpHandler.GrpcOk(reply);
                   }

                   return FakeGrpcHttpHandler.GrpcStatusOnly(StatusCode.Unimplemented, path);
               }))
        using (var channel = GrpcChannel.ForAddress(
                   "http://localhost:5000",
                   new GrpcChannelOptions
                   {
                       HttpHandler = grpcHandler,
                   }))
        {
            var tokenMock = new Mock<IFileScanGrpcAccessTokenProvider>(MockBehavior.Strict);
            tokenMock.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("bearer-xyz");

            using (var sut = new FileScanGrpcScannerClient(
                       channel,
                       new FileScanGrpcClientOptions
                       {
                           Timeout = TimeSpan.FromSeconds(10),
                           MaxUnaryRetryAttempts = 2,
                           InitialRetryBackoff = TimeSpan.FromMilliseconds(5),
                           ChunkSizeBytes = 4096,
                       },
                       tokenMock.Object))
            {
                var status = await sut.GetEnginesStatusAsync(ct);
                status.AllHealthy.Should().BeTrue();
                enginesStatusAttempts.Should().Be(2);
                capturedAuth.Should().Be("Bearer bearer-xyz");

                var bytesRes = await sut.ScanBytesAsync(
                    new byte[]
                    {
                        1,
                        2,
                        3,
                    },
                    cancellationToken: ct);
                bytesRes.Verdict.Should().Be(ScanVerdict.Clean);

                var refCallRes = await sut.ScanReferenceAsync(refReq, ct);
                refCallRes.Verdict.Should().Be(ScanVerdict.Clean);

                await using (var s5 = new MemoryStream([1, 2, 3, 4, 5]))
                {
                    var streamRes = await sut.ScanStreamAsync(s5, expectedLength: null, options: null, ct);
                    streamRes.Verdict.Should().Be(ScanVerdict.Clean);
                }

                await using (var tooMany = new MemoryStream([1, 2, 3, 4, 5]))
                {
                    Func<Task<Contracts.ScanResponse>> overAct = async () =>
                        await sut.ScanStreamAsync(tooMany, expectedLength: 2, options: null, ct);
                    await overAct.Should().ThrowAsync<InvalidDataException>();
                }

                await using (var tooFew = new MemoryStream([1, 2]))
                {
                    Func<Task<Contracts.ScanResponse>> underAct = async () =>
                        await sut.ScanStreamAsync(tooFew, expectedLength: 5, options: null, ct);
                    await underAct.Should().ThrowAsync<InvalidDataException>();
                }
            }

            // Test disposed instance throws ObjectDisposedException
            using (var disposedClient = new FileScanGrpcScannerClient(channel))
            {
#pragma warning disable IDISP016, IDISP017 // Deliberately verifying ObjectDisposedException after Dispose().
                disposedClient.Dispose();
                Func<Task<Contracts.EnginesStatusResponse>> disposedAct = async () =>
                    await disposedClient.GetEnginesStatusAsync(ct);
#pragma warning restore IDISP016, IDISP017
                await disposedAct.Should().ThrowAsync<ObjectDisposedException>();
            }
        }

        // DI extensions & invalid Address validation
        var grpcSvc1 = new ServiceCollection();
        grpcSvc1.AddFileScanGrpcClient(o => o.Address = "https://localhost:5005");
        await using (var sp = grpcSvc1.BuildServiceProvider())
        {
            sp.GetRequiredService<IFileScanGrpcScannerClient>().Should().NotBeNull();
        }

        var grpcCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["FileScanGrpcClient:Address"] = "https://localhost:5006",
                })
            .Build();
        var grpcSvc2 = new ServiceCollection();
        grpcSvc2.AddFileScanGrpcClient(grpcCfg);
        await using (var sp = grpcSvc2.BuildServiceProvider())
        {
            sp.GetRequiredService<IFileScanGrpcScannerClient>().Should().NotBeNull();
        }

        var grpcBadSvc = new ServiceCollection();
        grpcBadSvc.AddFileScanGrpcClient(o => o.Address = "not-a-uri");
        await using var spBadGrpc = grpcBadSvc.BuildServiceProvider();
        ((Action)(() => _ = spBadGrpc.GetRequiredService<IFileScanGrpcScannerClient>())).Should()
            .Throw<InvalidOperationException>();
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            fn is not null
                ? fn(request, cancellationToken)
                : throw new InvalidOperationException("DelegateHandler fn was null.");
    }

    private sealed class FakeGrpcHttpHandler(
        Func<string, HttpRequestHeaders, HttpContent, CancellationToken, Task<HttpResponseMessage>> fn)
        : HttpMessageHandler
    {
        public static HttpResponseMessage GrpcOk(IMessage message)
        {
            var payload = message.ToByteArray();
            var framed = new byte[5 + payload.Length];
            framed[0] = 0;
            BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(1, 4), payload.Length);
            payload.CopyTo(framed, 5);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                Content = new ByteArrayContent(framed),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            resp.TrailingHeaders.Add("grpc-status", "0");
            return resp;
        }

        public static HttpResponseMessage GrpcStatusOnly(
            StatusCode code,
            string detail)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                Content = new ByteArrayContent([]),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            resp.TrailingHeaders.Add("grpc-status", ((int)code).ToString(CultureInfo.InvariantCulture));
            resp.TrailingHeaders.Add("grpc-message", detail);
            return resp;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            fn is not null
                ? fn(request.RequestUri!.AbsolutePath, request.Headers, request.Content!, cancellationToken)
                : throw new InvalidOperationException("FakeGrpcHttpHandler fn was null.");
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            var remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(count, remaining);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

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
    }
}
