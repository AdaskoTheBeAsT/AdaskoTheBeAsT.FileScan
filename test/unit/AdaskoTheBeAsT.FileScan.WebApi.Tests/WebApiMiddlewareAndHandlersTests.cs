using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.V1;
using AdaskoTheBeAsT.FileScan.WebApi.Endpoints;
using AdaskoTheBeAsT.FileScan.WebApi.Grpc;
using AdaskoTheBeAsT.FileScan.WebApi.Hosting;
using AdaskoTheBeAsT.FileScan.WebApi.Middleware;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using AwesomeAssertions;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.WebApi.Tests;

public sealed class WebApiMiddlewareAndHandlersTests
{
    [Fact]
    public void LogEntrySanitizer_SanitizesDisallowedCharsAndRedactsSensitiveHeaders()
    {
        LogEntrySanitizer.Sanitize(input: null).Should().BeEmpty();
        LogEntrySanitizer.Sanitize(string.Empty).Should().BeEmpty();
        LogEntrySanitizer.Sanitize("ok\r\n\t\u200B\u202E\u2066\uFEFFvalue").Should().Be("okvalue");
        LogEntrySanitizer.Sanitize("abcdef", 3).Should().Be("abc");
        LogEntrySanitizer.Sanitize("abcdef", 0).Should().Be("abcdef");

        LogEntrySanitizer.IsSensitiveHeader(null).Should().BeFalse();
        LogEntrySanitizer.IsSensitiveHeader("   ").Should().BeFalse();
        LogEntrySanitizer.IsSensitiveHeader("Authorization").Should().BeTrue();
        LogEntrySanitizer.IsSensitiveHeader("  x-api-key ").Should().BeTrue();
        LogEntrySanitizer.IsSensitiveHeader("X-Correlation-ID").Should().BeFalse();

        LogEntrySanitizer.RedactHeaderValue("Cookie", "secret=1").Should().Be("[REDACTED]");
        LogEntrySanitizer.RedactHeaderValue("X-Custom", "a\nb").Should().Be("ab");
    }

    [Fact]
    public void ScanOptionsValidatorAndResponseFactory_ValidateAndMapResults()
    {
        var config = new FileScanWebApiOptions
        {
            MaxAllowedTimeoutSeconds = 60,
            MaxAllowedMatchesPerPattern = 100,
        };

        Action nullConfig = () => FileScanScanOptionsValidator.Validate(options: null, config: null!);
        nullConfig.Should().Throw<ArgumentNullException>();
        FileScanScanOptionsValidator.Validate(options: null, config).Should().BeNull();
        FileScanScanOptionsValidator.Validate(
                new ScanEngineOptions
                {
                    TimeoutSeconds = 0,
                },
                config)
            .Should()
            .Contain("TimeoutSeconds");
        FileScanScanOptionsValidator.Validate(
                new ScanEngineOptions
                {
                    TimeoutSeconds = 61,
                },
                config)
            .Should()
            .Contain("TimeoutSeconds");
        FileScanScanOptionsValidator.Validate(
                new ScanEngineOptions
                {
                    MaxMatchesPerPattern = 0,
                },
                config)
            .Should()
            .Contain("MaxMatchesPerPattern");
        FileScanScanOptionsValidator.Validate(
                new ScanEngineOptions
                {
                    MaxMatchesPerPattern = 101,
                },
                config)
            .Should()
            .Contain("MaxMatchesPerPattern");
        FileScanScanOptionsValidator.Validate(
                new ScanEngineOptions
                {
                    TimeoutSeconds = 30,
                    MaxMatchesPerPattern = 50,
                },
                config)
            .Should()
            .BeNull();

        Action nullResult = () => FileScanScanResponseFactory.ToScanResponse(null!);
        nullResult.Should().Throw<ArgumentNullException>();
        var result = new ScanEngineResult(
            EngineName: "yarax",
            Verdict: ScanVerdict.Infected,
            ScannedBytes: 42,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: "r1",
            Findings: [new ScanFinding("yarax", "RuleA")],
            FailureCode: ScanFailureCode.None,
            Duration: TimeSpan.FromMilliseconds(12.5),
            ErrorMessage: null);
        var mapped = FileScanScanResponseFactory.ToScanResponse(result);
        mapped.Verdict.Should().Be(ScanVerdict.Infected);
        mapped.ScannedBytes.Should().Be(42);
        mapped.DurationMilliseconds.Should().Be(12.5);
        mapped.Engines.Should().ContainSingle();
    }

    [Fact]
    public async Task ApiNoCacheMiddleware_SetsHeadersOnlyForApiPathsAsync()
    {
        Action nullNext = () => _ = new ApiNoCacheMiddleware(null!);
        nullNext.Should().Throw<ArgumentNullException>();

        var mw = new ApiNoCacheMiddleware(_ => Task.CompletedTask);
        Func<Task> nullCtx = async () => await mw.InvokeAsync(null!);
        await nullCtx.Should().ThrowAsync<ArgumentNullException>();

        var apiCtx = CreateContextWithStartingHook("/api/v1/filescan/scan", out var fireApiStarting);
        await mw.InvokeAsync(apiCtx);
        await fireApiStarting();
        apiCtx.Response.Headers[HeaderNames.CacheControl].ToString().Should().Be("no-store");
        apiCtx.Response.Headers[HeaderNames.Pragma].ToString().Should().Be("no-cache");
        apiCtx.Response.Headers[HeaderNames.Expires].ToString().Should().Be("0");

        var healthCtx = CreateContextWithStartingHook("/health/live", out var fireHealthStarting);
        await mw.InvokeAsync(healthCtx);
        await fireHealthStarting();
        healthCtx.Response.Headers.Should().NotContainKey(HeaderNames.CacheControl);
    }

    [Fact]
    public async Task CallerIdentityMiddleware_PopulatesItemsActivityAndScopesAsync()
    {
        var logger = NullLogger<CallerIdentityMiddleware>.Instance;
        Action nullNext = () => _ = new CallerIdentityMiddleware(null!, logger);
        nullNext.Should().Throw<ArgumentNullException>();
        Action nullLogger = () => _ = new CallerIdentityMiddleware(_ => Task.CompletedTask, null!);
        nullLogger.Should().Throw<ArgumentNullException>();

        var mw = new CallerIdentityMiddleware(_ => Task.CompletedTask, logger);

        // 1. Anonymous without Activity
        var anonCtx = new DefaultHttpContext();
        await mw.InvokeAsync(anonCtx);
        anonCtx.Items[FileScanAuthConstants.CallerOidItemKey].Should().Be("anonymous");
        anonCtx.Items[FileScanAuthConstants.CallerIdTypeItemKey].Should().Be("anonymous");

        // 2. Authenticated with oid/azp/tid/idtyp + active Activity
        using var activity = new Activity("test-caller");
        activity.Start();
        var authCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [
                        new Claim("oid", "user-123"),
                        new Claim("azp", "app-456"),
                        new Claim("tid", "tenant-789"),
                        new Claim("idtyp", "app"),
                    ],
                    "Bearer")),
        };
        await mw.InvokeAsync(authCtx);
        authCtx.Items[FileScanAuthConstants.CallerOidItemKey].Should().Be("user-123");
        authCtx.Items[FileScanAuthConstants.CallerAppIdItemKey].Should().Be("app-456");
        authCtx.Items[FileScanAuthConstants.CallerTenantIdItemKey].Should().Be("tenant-789");
        authCtx.Items[FileScanAuthConstants.CallerIdTypeItemKey].Should().Be("app");
        activity.GetTagItem("enduser.id").Should().Be("user-123");
        activity.GetTagItem("client.app_id").Should().Be("app-456");
        activity.GetTagItem("azure.tenant.id").Should().Be("tenant-789");

        // 3. Authenticated user with scp claim (no idtyp) -> resolves to "user"
        var scpCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [
                        new Claim("sub", "sub-1"),
                        new Claim("scp", "FileScan.Scan"),
                    ],
                    "Bearer")),
        };
        await mw.InvokeAsync(scpCtx);
        scpCtx.Items[FileScanAuthConstants.CallerOidItemKey].Should().Be("sub-1");
        scpCtx.Items[FileScanAuthConstants.CallerIdTypeItemKey].Should().Be("user");

        // 4. Authenticated app without idtyp or scp -> resolves to "app"
        var appCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("appid", "client-1")], "Bearer")),
        };
        await mw.InvokeAsync(appCtx);
        appCtx.Items[FileScanAuthConstants.CallerIdTypeItemKey].Should().Be("app");
        appCtx.Items[FileScanAuthConstants.CallerAppIdItemKey].Should().Be("client-1");
    }

    [Fact]
    public async Task CorrelationIdMiddleware_ResolvesHeaderBaggageTraceIdAndGuidAsync()
    {
        CorrelationIdMiddleware.IsValidCorrelationId(null).Should().BeFalse();
        CorrelationIdMiddleware.IsValidCorrelationId("bad id!").Should().BeFalse();
        CorrelationIdMiddleware.IsValidCorrelationId(new string('a', 65)).Should().BeFalse();
        CorrelationIdMiddleware.IsValidCorrelationId("corr_1.2-3").Should().BeTrue();

        var logger = NullLogger<CorrelationIdMiddleware>.Instance;
        var mw = new CorrelationIdMiddleware(_ => Task.CompletedTask, logger);

        // 1. Valid header
        var headerCtx = CreateContextWithStartingHook("/api/v1/filescan/scan", out var fireStarting);
        headerCtx.Request.Headers[FileScanAuthConstants.CorrelationIdHeaderName] = "req-123";
        using (var activity = new Activity("test-corr"))
        {
            activity.Start();
            await mw.InvokeAsync(headerCtx);
            await fireStarting();
            headerCtx.Items[FileScanAuthConstants.CorrelationIdItemKey].Should().Be("req-123");
            headerCtx.Response.Headers[FileScanAuthConstants.CorrelationIdHeaderName].ToString().Should().Be("req-123");
            activity.GetBaggageItem("correlation.id").Should().Be("req-123");

            // 2. Invalid header falls back to baggage
            var baggageCtx = new DefaultHttpContext();
            baggageCtx.Request.Headers[FileScanAuthConstants.CorrelationIdHeaderName] = "invalid!@#";
            CorrelationIdMiddleware.ResolveSafeCorrelationId(baggageCtx).Should().Be("req-123");
        }

        // 3. Activity with TraceId but no baggage falls back to TraceId
        using (var traceActivity = new Activity("trace-only"))
        {
            traceActivity.SetIdFormat(ActivityIdFormat.W3C).Start();
            var resolved = CorrelationIdMiddleware.ResolveSafeCorrelationId(new DefaultHttpContext());
            resolved.Should().Be(traceActivity.TraceId.ToString());
        }

        // 4. No header and no Activity falls back to GUID
        var guidId = CorrelationIdMiddleware.ResolveSafeCorrelationId(new DefaultHttpContext());
        Guid.TryParse(guidId, out _).Should().BeTrue();
    }

    [Fact]
    public async Task EndpointSecurityLimitsMiddleware_EnforcesContentTypeAndBodyLimitsAsync()
    {
        var opts = Microsoft.Extensions.Options.Options.Create(
            new FileScanWebApiOptions
            {
                MaxFileBytes = 1000,
                MaxInMemoryScanBytes = 500,
                MaxJsonScanBytes = 300,
            });
        EndpointSecurityLimitsMiddleware.ComputeMaxJsonRequestBodyBytes(opts.Value)
            .Should()
            .Be(400 + (16 * 1024));

        var pdsMock = new Mock<IProblemDetailsService>(MockBehavior.Strict);
        pdsMock.Setup(s => s.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(value: true);

        var nextCalled = 0;
        var mwWithPds = new EndpointSecurityLimitsMiddleware(
            _ =>
            {
                nextCalled++;
                return Task.CompletedTask;
            },
            opts,
            pdsMock.Object);

        // 1. No endpoint -> passthrough
        await mwWithPds.InvokeAsync(new DefaultHttpContext());
        nextCalled.Should().Be(1);

        // 2. Wrong / missing / malformed Content-Type -> 415
        foreach (var badCt in new[]
                 {
                     null,
                     "not a valid media type ;;;",
                     "text/plain",
                 })
        {
            var ctx = CreateEndpointContext(
                new RequiredContentTypeMetadata("application/json"));
            ctx.Request.ContentType = badCt;
            await mwWithPds.InvokeAsync(ctx);
            ctx.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        }

        // 3. StreamScan body limit exceeded -> 413 + sets MaxRequestBodySize when writable
        var writableLimit = new FakeBodySizeFeature
        {
            IsReadOnly = false,
        };
        var streamOversized = CreateEndpointContext(
            new RequiredContentTypeMetadata("application/octet-stream"),
            new FileScanEndpointBodyLimitMetadata(FileScanEndpointBodyLimitKind.StreamScan));
        streamOversized.Features.Set<IHttpMaxRequestBodySizeFeature>(writableLimit);
        streamOversized.Request.ContentType = "application/octet-stream";
        streamOversized.Request.ContentLength = 2000;
        await mwWithPds.InvokeAsync(streamOversized);
        writableLimit.MaxRequestBodySize.Should().Be(1000);
        streamOversized.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        // 4. JsonScan body limit exceeded with fallback (problemDetailsService returns false -> TypedResults.Problem)
        var pdsFalseMock = new Mock<IProblemDetailsService>(MockBehavior.Strict);
        pdsFalseMock.Setup(s => s.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(value: false);
        var mwFallback = new EndpointSecurityLimitsMiddleware(_ => Task.CompletedTask, opts, pdsFalseMock.Object);

        var readOnlyLimit = new FakeBodySizeFeature
        {
            IsReadOnly = true,
        };
        var jsonOversized = CreateEndpointContext(
            new RequiredContentTypeMetadata("application/json"),
            new FileScanEndpointBodyLimitMetadata(FileScanEndpointBodyLimitKind.JsonScan));
        jsonOversized.Features.Set<IHttpMaxRequestBodySizeFeature>(readOnlyLimit);
        jsonOversized.Request.ContentType = "application/json; charset=utf-8";
        jsonOversized.Request.ContentLength = 100_000;
        await using var problemSp = BuildMinimalProblemServices();
        jsonOversized.RequestServices = problemSp;
        jsonOversized.Response.Body = new MemoryStream();
        await mwFallback.InvokeAsync(jsonOversized);
        jsonOversized.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        // 5. Valid Content-Type and body size -> calls next
        var validCtx = CreateEndpointContext(
            new RequiredContentTypeMetadata("application/octet-stream"),
            new FileScanEndpointBodyLimitMetadata((FileScanEndpointBodyLimitKind)99));
        validCtx.Request.ContentType = "application/octet-stream";
        validCtx.Request.ContentLength = 50;
        await mwWithPds.InvokeAsync(validCtx);
        nextCalled.Should().Be(2);
    }

    [Fact]
    public async Task TokenBlacklistMiddleware_CoversPassthroughAndRevokedTokensAsync()
    {
        Action emptyKey = () => TokenBlacklistMiddleware.ComputeRevocationCacheKey(" ");
        emptyKey.Should().Throw<ArgumentException>();
        var key = TokenBlacklistMiddleware.ComputeRevocationCacheKey("jti-1");
        key.Should().StartWith("filescan:revoked:jwt:");

        var logger = NullLogger<TokenBlacklistMiddleware>.Instance;
        var nextCalls = 0;
        RequestDelegate next = _ =>
        {
            nextCalls++;
            return Task.CompletedTask;
        };

        // 1. Null cache -> passthrough
        var mwNoCache = new TokenBlacklistMiddleware(next, logger);
        await mwNoCache.InvokeAsync(new DefaultHttpContext());
        nextCalls.Should().Be(1);

        var cacheMock = new Mock<IDistributedCache>(MockBehavior.Strict);
        var pdsMock = new Mock<IProblemDetailsService>(MockBehavior.Strict);
        pdsMock.Setup(s => s.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(value: true);

        var mw = new TokenBlacklistMiddleware(next, logger, cacheMock.Object, pdsMock.Object);

        // 2. Unauthenticated request passes through
        await mw.InvokeAsync(new DefaultHttpContext());
        nextCalls.Should().Be(2);

        // 3. Authenticated with no jti and no Bearer header -> passthrough
        var noKeyCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "1")], "Bearer")),
        };
        await mw.InvokeAsync(noKeyCtx);
        nextCalls.Should().Be(3);

        // 4. Authenticated with jti not in cache -> passthrough
        cacheMock.Setup(c => c.GetAsync(
                TokenBlacklistMiddleware.ComputeRevocationCacheKey("jti-ok"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[]?)null);
        var okCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("jti", "jti-ok")], "Bearer")),
        };
        await mw.InvokeAsync(okCtx);
        nextCalls.Should().Be(4);

        // 5. Revoked jti -> 401 via IProblemDetailsService
        cacheMock.Setup(c => c.GetAsync(
                TokenBlacklistMiddleware.ComputeRevocationCacheKey("jti-bad"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([1]);
        var revokedJtiCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("jti", "jti-bad")], "Bearer")),
        };
        revokedJtiCtx.Items[FileScanAuthConstants.CorrelationIdItemKey] = "corr-1";
        await mw.InvokeAsync(revokedJtiCtx);
        revokedJtiCtx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

        // 6. Revoked raw Bearer token (fallback to TypedResults.Problem)
        cacheMock.Setup(c => c.GetAsync(
                TokenBlacklistMiddleware.ComputeRevocationCacheKey("raw-tok"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([1]);
        var mwFallback = new TokenBlacklistMiddleware(next, logger, cacheMock.Object);
        await using var problemSp = BuildMinimalProblemServices();
        var revokedBearerCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "1")], "Bearer")),
            RequestServices = problemSp,
        };
        revokedBearerCtx.Request.Headers.Authorization = "Bearer raw-tok";
        revokedBearerCtx.Response.Body = new MemoryStream();
        await mwFallback.InvokeAsync(revokedBearerCtx);
        revokedBearerCtx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task ExceptionHandlers_MapEveryDomainAndFallbackExceptionAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdsTrue = new Mock<IProblemDetailsService>(MockBehavior.Strict);
        pdsTrue.Setup(s => s.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(value: true);

        var pdsFalse = new Mock<IProblemDetailsService>(MockBehavior.Strict);
        pdsFalse.Setup(s => s.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(value: false);

        var domainHandler = new FileScanExceptionHandler(problemDetailsService: pdsTrue.Object);
        var fallbackHandler = new GlobalFallbackExceptionHandler(problemDetailsService: pdsTrue.Object);

        // Response already started -> returns false
        var startedCtx = CreateStartedContext();
        (await domainHandler.TryHandleAsync(startedCtx, new TimeoutException(), ct)).Should().BeFalse();
        (await fallbackHandler.TryHandleAsync(startedCtx, new InvalidOperationException(), ct)).Should().BeFalse();

        // Unmapped exception in FileScanExceptionHandler -> returns false
        (await domainHandler.TryHandleAsync(new DefaultHttpContext(), new InvalidOperationException("unmapped"), ct))
            .Should()
            .BeFalse();

        var cases = new (Exception Ex, int ExpectedStatus, string? ExpectedRetryAfter)[]
        {
            (new FileScanStoreNotFoundException("s"), StatusCodes.Status400BadRequest, null),
            (new FileScanInvalidObjectKeyException("k"), StatusCodes.Status400BadRequest, null),
            (new FileScanPayloadNotFoundException("s", "k"), StatusCodes.Status404NotFound, null),
            (new FileScanPayloadVersionMismatchException("s", "k", "v1", "v2"), StatusCodes.Status409Conflict, null),
            (new ArgumentOutOfRangeException(message: "out of range", innerException: null),
                StatusCodes.Status400BadRequest, null),
            (new FileScanPayloadTooLargeException(10, 20), StatusCodes.Status413PayloadTooLarge, null),
            (new FileScanStagingBusyException("busy"), StatusCodes.Status503ServiceUnavailable, "5"),
            (new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge),
                StatusCodes.Status413PayloadTooLarge, null),
            (new BadHttpRequestException("bad ct", StatusCodes.Status415UnsupportedMediaType),
                StatusCodes.Status415UnsupportedMediaType, null),
            (new BadHttpRequestException("json", new JsonException("bad json")), StatusCodes.Status400BadRequest, null),
            (new JsonException("raw json"), StatusCodes.Status400BadRequest, null),
            (new BadHttpRequestException("bad req", StatusCodes.Status400BadRequest), StatusCodes.Status400BadRequest,
                null),
            (new InvalidDataException("framing"), StatusCodes.Status400BadRequest, null),
            (new TimeoutException("timed out"), StatusCodes.Status504GatewayTimeout, null),
        };

        foreach (var (ex, expectedStatus, expectedRetry) in cases)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = "/api/v1/filescan/scan";
            (await domainHandler.TryHandleAsync(ctx, ex, ct)).Should().BeTrue();
            ctx.Response.StatusCode.Should().Be(expectedStatus);
            if (expectedRetry is not null)
            {
                ctx.Response.Headers[HeaderNames.RetryAfter].ToString().Should().Be(expectedRetry);
            }
        }

        // Exercise TypedResults.Problem fallback path when TryWriteAsync returns false
        await using var problemSp = BuildMinimalProblemServices();
        var domainFallback = new FileScanExceptionHandler(problemDetailsService: pdsFalse.Object);
        var fallbackCtx = new DefaultHttpContext
        {
            RequestServices = problemSp,
        };
        fallbackCtx.Response.Body = new MemoryStream();
        (await domainFallback.TryHandleAsync(fallbackCtx, new TimeoutException(), ct)).Should().BeTrue();
        fallbackCtx.Response.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);

        // GlobalFallbackExceptionHandler with true and false ProblemDetailsService
        var gCtx1 = new DefaultHttpContext();
        (await fallbackHandler.TryHandleAsync(gCtx1, new InvalidOperationException("boom"), ct)).Should().BeTrue();
        gCtx1.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);

        var globalFallback = new GlobalFallbackExceptionHandler(problemDetailsService: pdsFalse.Object);
        var gCtx2 = new DefaultHttpContext
        {
            RequestServices = problemSp,
        };
        gCtx2.Response.Body = new MemoryStream();
        (await globalFallback.TryHandleAsync(gCtx2, new InvalidOperationException("boom"), ct)).Should().BeTrue();
        gCtx2.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task FileScanEngineReadinessHealthCheck_CoversSingleMultiAndFaultedEnginesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Action nullEngine = () => _ = new FileScanEngineReadinessHealthCheck(null!);
        nullEngine.Should().Throw<ArgumentNullException>();

        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.EngineName).Returns("yarax");
        engineMock.Setup(e => e.CheckHealthAsync(ct))
            .ReturnsAsync(
                new ScanEngineHealth(
                    "yarax",
                    IsHealthy: true,
                    EngineVersion: "1.2",
                    RulesOrDatabaseVersion: "r1",
                    Description: "ok"));

        var check = new FileScanEngineReadinessHealthCheck(engineMock.Object);
        var healthy = await check.CheckHealthAsync(new HealthCheckContext(), ct);
        healthy.Status.Should().Be(HealthStatus.Healthy);
        healthy.Data["engineVersion"].Should().Be("1.2");
        healthy.Data["rulesOrDatabaseVersion"].Should().Be("r1");

        engineMock.Setup(e => e.CheckHealthAsync(ct))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: false));
        var unhealthy = await check.CheckHealthAsync(new HealthCheckContext(), ct);
        unhealthy.Status.Should().Be(HealthStatus.Unhealthy);

        // CollectEnginesStatusAsync with 0 registrations uses activeEngine
        await using var sp = new ServiceCollection().BuildServiceProvider();
        var singleStatus = await FileScanEngineReadinessHealthCheck.CollectEnginesStatusAsync(
            sp,
            [],
            engineMock.Object,
            timeProvider: null,
            ct);
        singleStatus.Engines.Should().ContainSingle();

        // CollectEnginesStatusAsync with multiple registrations including a throwing engine
        var throwingEngine = new Mock<IScanEngine>(MockBehavior.Strict);
        throwingEngine.SetupGet(e => e.EngineName).Returns("clamav");
        throwingEngine.Setup(e => e.CheckHealthAsync(ct)).ThrowsAsync(new InvalidOperationException("daemon down"));

        var regs = new[]
        {
            new ScanEngineRegistration("yarax", _ => engineMock.Object),
            new ScanEngineRegistration("clamav", _ => throwingEngine.Object),
        };
        var multiStatus = await FileScanEngineReadinessHealthCheck.CollectEnginesStatusAsync(
            sp,
            regs,
            engineMock.Object,
            TimeProvider.System,
            ct);
        multiStatus.Engines.Should().HaveCount(2);
        multiStatus.Engines[1].IsHealthy.Should().BeFalse();
        multiStatus.Engines[1].Description.Should().Be("daemon down");

        // Canceled token rethrows OperationCanceledException
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var canceledEngine = new Mock<IScanEngine>(MockBehavior.Strict);
        canceledEngine.Setup(e => e.CheckHealthAsync(cts.Token)).ThrowsAsync(new OperationCanceledException(cts.Token));
        Func<Task<Contracts.EnginesStatusResponse>> canceledAct = async () =>
            await FileScanEngineReadinessHealthCheck.CollectEnginesStatusAsync(
                sp,
                [],
                canceledEngine.Object,
                timeProvider: null,
                cts.Token);
        await canceledAct.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task FileScanGrpcExceptionInterceptor_MapsAllExceptionsAndPassesThroughRpcExceptionAsync()
    {
        var interceptor = new FileScanGrpcExceptionInterceptor();
        var ctx = new TestServerCallContext("/filescan.v1.FileScanScanner/ScanBytes", CancellationToken.None);

        // Unary success & RpcException passthrough
        (await interceptor.UnaryServerHandler(
                "req",
                ctx,
                static (
                    _,
                    _) => Task.FromResult("ok"))).Should()
            .Be("ok");
        Func<Task<string>> passthrough = async () => await interceptor.UnaryServerHandler<string, string>(
            "req",
            ctx,
            static (
                _,
                _) => Task.FromException<string>(new RpcException(new Status(StatusCode.PermissionDenied, "denied"))));
        (await passthrough.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should()
            .Be(StatusCode.PermissionDenied);

        // ClientStreaming success, RpcException passthrough, and mapped exception
        var emptyStream = new ListAsyncStreamReader<string>([]);
        (await interceptor.ClientStreamingServerHandler(
                emptyStream,
                ctx,
                static (
                    _,
                    _) => Task.FromResult("ok")))
            .Should()
            .Be("ok");
        Func<Task<string>> streamRpcEx = async () => await interceptor.ClientStreamingServerHandler<string, string>(
            emptyStream,
            ctx,
            static (
                _,
                _) => Task.FromException<string>(new RpcException(new Status(StatusCode.Aborted, "aborted"))));
        (await streamRpcEx.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Aborted);
        Func<Task<string>> streamMapped = async () => await interceptor.ClientStreamingServerHandler<string, string>(
            emptyStream,
            ctx,
            static (
                _,
                _) => Task.FromException<string>(new TimeoutException("timeout")));
        (await streamMapped.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should()
            .Be(StatusCode.DeadlineExceeded);

        // Caller cancellation
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var canceledCtx = new TestServerCallContext("/filescan.v1.FileScanScanner/ScanBytes", cts.Token);
        Func<Task<string>> cancelAct = async () => await interceptor.UnaryServerHandler<string, string>(
            "req",
            canceledCtx,
            (
                    _,
                    callContext) =>
                Task.FromException<string>(new OperationCanceledException(callContext.CancellationToken)));
        (await cancelAct.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Cancelled);

        // All 10 ClassifyException branches
        var classifications = new (Exception Ex, StatusCode Code, string ErrorCode)[]
        {
            (new FileScanStoreNotFoundException("s"), StatusCode.InvalidArgument, "store_not_found"),
            (new FileScanInvalidObjectKeyException("k"), StatusCode.InvalidArgument, "invalid_object_key"),
            (new FileScanPayloadNotFoundException("s", "k"), StatusCode.NotFound, "payload_not_found"),
            (new FileScanPayloadVersionMismatchException("s", "k", "1", "2"), StatusCode.FailedPrecondition,
                "version_mismatch"),
            (new FileScanPayloadTooLargeException(10, 20), StatusCode.ResourceExhausted, "payload_too_large"),
            (new FileScanStagingBusyException("busy"), StatusCode.Unavailable, "staging_busy"),
            (new InvalidDataException("bad"), StatusCode.InvalidArgument, "invalid_payload"),
            (new ArgumentOutOfRangeException(message: "out of range", innerException: null), StatusCode.InvalidArgument,
                "invalid_argument"),
            (new TimeoutException("to"), StatusCode.DeadlineExceeded, "scan_timeout"),
            (new InvalidOperationException("oops"), StatusCode.Internal, "internal_error"),
        };

        foreach (var (ex, expectedCode, expectedError) in classifications)
        {
            var mapped = interceptor.MapToRpcException(ex, ctx);
            mapped.StatusCode.Should().Be(expectedCode);
            mapped.Trailers.GetValue(FileScanGrpcExceptionInterceptor.ErrorTrailerKey).Should().Be(expectedError);
        }
    }

    [Fact]
    public async Task FileScanGrpcScannerService_CoversScanBytesStreamReferenceStatusAndErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var engineMock = new Mock<IScanEngine>(MockBehavior.Strict);
        engineMock.SetupGet(e => e.EngineName).Returns("yarax");
        engineMock.SetupGet(e => e.MaximumFileBytes).Returns(100);
        engineMock.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: true));
        engineMock.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                It.IsAny<long?>(),
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                Stream s,
                long? _,
                ScanEngineOptions? _,
                CancellationToken token) => DrainAndReturnCleanAsync(s, token));

        var refScannerMock = new Mock<IReferenceScannerService>(MockBehavior.Strict);
        refScannerMock.Setup(r => r.ScanReferenceAsync(
                It.IsAny<Contracts.ScanReferenceRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new ReferenceScanResult
                {
                    StoreName = "s",
                    ObjectKey = "k",
                    Verdict = ScanVerdict.Clean,
                    ScannedBytes = 5,
                });

        var opts = Microsoft.Extensions.Options.Options.Create(
            new FileScanWebApiOptions
            {
                MaxFileBytes = 50,
                MaxInMemoryScanBytes = 20,
                MaxAllowedTimeoutSeconds = 30,
            });
        await using var sp = new ServiceCollection().BuildServiceProvider();
        var service = new FileScanGrpcScannerService(engineMock.Object, refScannerMock.Object, [], sp, opts);
        var callCtx = new TestServerCallContext("/filescan.v1.FileScanScanner/Scan", ct);

        // 1. GetEnginesStatus returns configured engines
        var status = await service.GetEnginesStatus(new GetEnginesStatusRequest(), callCtx);
        status.Engines.Should().ContainSingle();

        // 2. ScanBytes success, too large, invalid options
        var bytesResp = await service.ScanBytes(
            new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanBytesRequest
            {
                Data = ByteString.CopyFromUtf8("hello"),
            },
            callCtx);
        bytesResp.ScannedBytes.Should().Be(5);

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> tooLargeBytes = async () => await service.ScanBytes(
            new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanBytesRequest
            {
                Data = ByteString.CopyFrom(new byte[30]),
            },
            callCtx);
        await tooLargeBytes.Should().ThrowAsync<FileScanPayloadTooLargeException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> badBytesOpts = async () => await service.ScanBytes(
            new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanBytesRequest
            {
                Data = ByteString.CopyFromUtf8("hi"),
                Options = new ScanOptions
                {
                    TimeoutSeconds = 999,
                },
            },
            callCtx);
        await badBytesOpts.Should().ThrowAsync<ArgumentOutOfRangeException>();

        // 3. ScanReference success & invalid options
        var refResp = await service.ScanReference(
            new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanReferenceRequest
            {
                StoreName = "s",
                ObjectKey = "k",
            },
            callCtx);
        refResp.Verdict.Should().Be(ScanVerdictProto.ScanVerdictClean);

        Func<Task<ScanReferenceResponse>> badRefOpts = async () => await service.ScanReference(
            new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanReferenceRequest
            {
                StoreName = "s",
                ObjectKey = "k",
                Options = new ScanOptions
                {
                    TimeoutSeconds = 999,
                },
            },
            callCtx);
        await badRefOpts.Should().ThrowAsync<ArgumentOutOfRangeException>();

        // 4. ScanStream valid multi-chunk with empty chunk
        var validStream = new ListAsyncStreamReader<ScanStreamRequest>(
        [
            new ScanStreamRequest
            {
                Header = new ScanStreamHeader
                {
                    ExpectedLength = 5,
                },
            },
            new ScanStreamRequest
            {
                Chunk = ByteString.Empty,
            },
            new ScanStreamRequest
            {
                Chunk = ByteString.CopyFromUtf8("he"),
            },
            new ScanStreamRequest
            {
                Chunk = ByteString.CopyFromUtf8("llo"),
            },
        ]);
        var streamResp = await service.ScanStream(validStream, callCtx);
        streamResp.ScannedBytes.Should().Be(5);

        // 5. ScanStream validation errors: empty stream, missing header, negative length, expected > max, second header, exceeds max, exceeds expected
        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> emptyStream = async () =>
            await service.ScanStream(new ListAsyncStreamReader<ScanStreamRequest>([]), callCtx);
        await emptyStream.Should().ThrowAsync<InvalidDataException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> chunkFirst = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Chunk = ByteString.CopyFromUtf8("a"),
                    },
                ]),
                callCtx);
        await chunkFirst.Should().ThrowAsync<InvalidDataException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> negLen = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader
                        {
                            ExpectedLength = -1,
                        },
                    },
                ]),
                callCtx);
        await negLen.Should().ThrowAsync<InvalidDataException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> declaredTooLarge = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader
                        {
                            ExpectedLength = 500,
                        },
                    },
                ]),
                callCtx);
        await declaredTooLarge.Should().ThrowAsync<FileScanPayloadTooLargeException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> secondHeader = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader(),
                    },
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader(),
                    },
                ]),
                callCtx);
        await secondHeader.Should().ThrowAsync<InvalidDataException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> exceedsMax = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader(),
                    },
                    new ScanStreamRequest
                    {
                        Chunk = ByteString.CopyFrom(new byte[60]),
                    },
                ]),
                callCtx);
        await exceedsMax.Should().ThrowAsync<FileScanPayloadTooLargeException>();

        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> exceedsExpected = async () =>
            await service.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader
                        {
                            ExpectedLength = 3,
                        },
                    },
                    new ScanStreamRequest
                    {
                        Chunk = ByteString.CopyFromUtf8("12345"),
                    },
                ]),
                callCtx);
        await exceedsExpected.Should().ThrowAsync<InvalidDataException>();

        // 6. Engine throws mid-stream -> cancels pump and rethrows engine exception
        var failingEngine = new Mock<IScanEngine>(MockBehavior.Strict);
        failingEngine.SetupGet(e => e.MaximumFileBytes).Returns(100);
        failingEngine.Setup(e => e.ScanStreamAsync(
                It.IsAny<Stream>(),
                It.IsAny<long?>(),
                It.IsAny<ScanEngineOptions?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("engine failed"));

        var failingSvc = new FileScanGrpcScannerService(failingEngine.Object, refScannerMock.Object, [], sp, opts);
        Func<Task<AdaskoTheBeAsT.FileScan.Grpc.V1.ScanResponse>> engineFailAct = async () =>
            await failingSvc.ScanStream(
                new ListAsyncStreamReader<ScanStreamRequest>(
                [
                    new ScanStreamRequest
                    {
                        Header = new ScanStreamHeader
                        {
                            ExpectedLength = 5,
                        },
                    },
                    new ScanStreamRequest
                    {
                        Chunk = ByteString.CopyFromUtf8("hello"),
                    },
                ]),
                callCtx);
        await engineFailAct.Should().ThrowAsync<TimeoutException>();
    }

    private static async Task<ScanEngineResult> DrainAndReturnCleanAsync(
        Stream stream,
        CancellationToken ct)
    {
        var buffer = new byte[64];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return new ScanEngineResult(
            EngineName: "yarax",
            Verdict: ScanVerdict.Clean,
            ScannedBytes: total,
            EngineVersion: "1.0",
            RulesOrDatabaseVersion: "r1",
            Findings: [],
            FailureCode: ScanFailureCode.None,
            Duration: TimeSpan.FromMilliseconds(1));
    }

    private static DefaultHttpContext CreateContextWithStartingHook(
        string path,
        out Func<Task> fireStarting)
    {
        var callbacks = new List<(Func<object, Task> Callback, object State)>();
        var responseFeature = new StartingResponseFeature(callbacks);
        var ctx = new DefaultHttpContext();
        ctx.Features.Set<IHttpResponseFeature>(responseFeature);
        ctx.Request.Path = path;
        fireStarting = async () =>
        {
            foreach (var (cb, state) in callbacks)
            {
                await cb(state);
            }
        };
        return ctx;
    }

    private static DefaultHttpContext CreateEndpointContext(params object[] metadata)
    {
        var ctx = new DefaultHttpContext();
        ctx.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test-ep"));
        return ctx;
    }

    private static DefaultHttpContext CreateStartedContext()
    {
        var ctx = new DefaultHttpContext();
        ctx.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        return ctx;
    }

    private static ServiceProvider BuildMinimalProblemServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private sealed class StartingResponseFeature(List<(Func<object, Task>, object)> callbacks)
        : HttpResponseFeature
    {
        public override void OnStarting(
            Func<object, Task> callback,
            object state) =>
            callbacks.Add((callback, state));
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class FakeBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; set; }

        public long? MaxRequestBodySize { get; set; }
    }

    private sealed class ListAsyncStreamReader<T>(IReadOnlyList<T> items) : IAsyncStreamReader<T>
    {
        private int _index = -1;

        public T Current => items[_index];

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _index++;
            return Task.FromResult(_index < items.Count);
        }
    }

    private sealed class TestServerCallContext(
        string method,
        CancellationToken ct) : ServerCallContext
    {
        protected override string MethodCore => method;

        protected override string HostCore => "localhost";

        protected override string PeerCore => "127.0.0.1";

        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);

        protected override Metadata RequestHeadersCore { get; } = [];

        protected override CancellationToken CancellationTokenCore => ct;

        protected override Metadata ResponseTrailersCore { get; } = [];

        protected override Status StatusCore { get; set; }

        protected override WriteOptions? WriteOptionsCore { get; set; }

        protected override AuthContext AuthContextCore => new(string.Empty, [with(StringComparer.Ordinal)]);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
