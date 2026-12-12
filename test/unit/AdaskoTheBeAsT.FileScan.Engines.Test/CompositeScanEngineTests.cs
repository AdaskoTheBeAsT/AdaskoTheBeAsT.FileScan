using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Engine.Composite;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

#pragma warning disable SCS0018, SEC0112, SEC0116 // Unit tests manage isolated temp directories under Path.GetTempPath().

namespace AdaskoTheBeAsT.FileScan.Engines.Test;

public sealed class CompositeScanEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public CompositeScanEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filescan-composite-test-{Guid.NewGuid():N}");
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
    public async Task ScanStreamAsync_SmallPayloadInMemory_ReadsSourceOnceAndFansOutToAllEnginesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = RandomNumberGenerator.GetBytes(2048);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(payload));

        var e1 = new HashingScanEngine("yarax", ScanVerdict.Clean, expectedHash);
        var e2 = new HashingScanEngine("clamav", ScanVerdict.Infected, expectedHash, findingId: "Win.Test.EICAR");

        var spool = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = _tempRoot,
                }));
        var sut = new CompositeScanEngine(
            [e1, e2],
            spool,
            Options.Create(
                new CompositeEngineOptions
                {
                    InMemoryThresholdBytes = 64 * 1024,
                }));

        await using var source = new SingleReadMemoryStream(payload);
        var result = await sut.ScanStreamAsync(source, expectedLength: payload.LongLength, cancellationToken: ct);

        source.TotalBytesRead.Should().Be(payload.LongLength);
        spool.ActiveSpools.Should().Be(0);
        Directory.GetFiles(_tempRoot).Should().BeEmpty();

        result.Verdict.Should().Be(ScanVerdict.Infected);
        result.SubResults.Should().HaveCount(2);
        result.Findings.Should()
            .ContainSingle(f => string.Equals(f.EngineName, "clamav", StringComparison.Ordinal)
                                && string.Equals(f.Identifier, "Win.Test.EICAR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScanStreamAsync_LargePayloadOverSpoolThreshold_SpoolsOnceAndSharesLockFreeRandomAccessViewsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = RandomNumberGenerator.GetBytes(32 * 1024);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(payload));

        // One engine supports trusted local path (like YARA-X mmap), two read via RandomAccessReadStream (like ClamAV / Remote).
        var eLocal = new HashingScanEngine("yarax", ScanVerdict.Clean, expectedHash, supportsLocalPath: true);
        var eStream1 = new HashingScanEngine("clamav", ScanVerdict.Clean, expectedHash);
        var eStream2 = new HashingScanEngine("yarax-remote", ScanVerdict.Clean, expectedHash);

        var spool = new FileScanSpoolManager(
            Options.Create(
                new FileScanSpoolOptions
                {
                    TempDirectory = _tempRoot,
                }));
        var sut = new CompositeScanEngine(
            [eLocal, eStream1, eStream2],
            spool,
            Options.Create(
                new CompositeEngineOptions
                {
                    InMemoryThresholdBytes = 1024,
                }));

        await using var source = new SingleReadMemoryStream(payload);
        var result = await sut.ScanStreamAsync(source, expectedLength: payload.LongLength, cancellationToken: ct);

        source.TotalBytesRead.Should().Be(payload.LongLength);
        eLocal.LocalFileCalls.Should().Be(1);
        result.Verdict.Should().Be(ScanVerdict.Clean);
        result.ScannedBytes.Should().Be(payload.LongLength);
        result.SubResults.Should().HaveCount(3);
        spool.ActiveSpools.Should().Be(0);
        Directory.GetFiles(_tempRoot).Should().BeEmpty();
    }

    [Fact]
    public async Task ScanStreamAsync_OneEngineThrowsException_FailsClosedWhilePreservingSiblingResultsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = new byte[64];

        var healthy = new Mock<IScanEngine>(MockBehavior.Strict);
        healthy.SetupGet(e => e.EngineName).Returns("yarax");
        healthy.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        healthy.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(value: false);
        healthy
            .Setup(e => e.ScanStreamAsync(It.IsAny<Stream>(), 64, options: null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineResult("yarax", ScanVerdict.Clean, 64, "1.1.0", "5", []));

        var crashing = new Mock<IScanEngine>(MockBehavior.Strict);
        crashing.SetupGet(e => e.EngineName).Returns("clamav");
        crashing.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        crashing.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(value: false);
        crashing
            .Setup(e => e.ScanStreamAsync(It.IsAny<Stream>(), 64, options: null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Simulated clamd reset"));

        var sut = new CompositeScanEngine([healthy.Object, crashing.Object]);
        await using var src = new MemoryStream(payload);
        var result = await sut.ScanStreamAsync(src, expectedLength: 64, cancellationToken: ct);

        result.Verdict.Should().Be(ScanVerdict.Failed);
        result.FailureCode.Should().Be(ScanFailureCode.ScanError);
        result.SubResults.Should().HaveCount(2);
        result.SubResults.Single(r => string.Equals(r.EngineName, "yarax", StringComparison.Ordinal))
            .Verdict.Should()
            .Be(ScanVerdict.Clean);
        result.SubResults.Single(r => string.Equals(r.EngineName, "clamav", StringComparison.Ordinal))
            .Verdict.Should()
            .Be(ScanVerdict.Failed);
    }

    [Fact]
    public async Task CheckHealthAsync_AggregatesAllChildrenAndReportsUnhealthyWhenAnyChildFailsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var e1 = new Mock<IScanEngine>(MockBehavior.Strict);
        e1.SetupGet(e => e.EngineName).Returns("yarax");
        e1.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        e1.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(value: true);
        e1.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("yarax", IsHealthy: true, "1.1.0", "12"));

        var e2 = new Mock<IScanEngine>(MockBehavior.Strict);
        e2.SetupGet(e => e.EngineName).Returns("clamav");
        e2.SetupGet(e => e.MaximumFileBytes).Returns(1024);
        e2.SetupGet(e => e.SupportsTrustedLocalFilePath).Returns(value: false);
        e2.Setup(e => e.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanEngineHealth("clamav", IsHealthy: false, Description: "clamd unreachable"));

        var sut = new CompositeScanEngine([e1.Object, e2.Object]);
        var health = await sut.CheckHealthAsync(ct);

        health.IsHealthy.Should().BeFalse();
        health.RulesOrDatabaseVersion.Should().Be("yarax:12,clamav");
        health.Description.Should().Contain("yarax=healthy");
        health.Description.Should().Contain("clamav=unhealthy");
    }

    private sealed class HashingScanEngine(
        string name,
        ScanVerdict verdict,
        string expectedSha256,
        string? findingId = null,
        bool supportsLocalPath = false) : IScanEngine
    {
        public string EngineName => name;

        public long MaximumFileBytes => 1024 * 1024;

        public bool SupportsTrustedLocalFilePath => supportsLocalPath;

        public int LocalFileCalls { get; private set; }

        public Task<ScanEngineHealth> CheckHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ScanEngineHealth(name, IsHealthy: true, "1.0", "1"));

        public async Task<ScanEngineResult> ScanStreamAsync(
            Stream source,
            long? expectedLength = null,
            ScanEngineOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await using var ms = new MemoryStream();
            await source.CopyToAsync(ms, cancellationToken);
            var data = ms.ToArray();
            Convert.ToHexStringLower(SHA256.HashData(data)).Should().Be(expectedSha256);
            ScanFinding[] findings = string.IsNullOrEmpty(findingId) ? [] : [new ScanFinding(name, findingId)];
            return new ScanEngineResult(name, verdict, expectedLength ?? data.LongLength, "1.0", "1", findings);
        }

        public async Task<ScanEngineResult> ScanLocalFileAsync(
            string trustedCanonicalPath,
            long expectedLength,
            ScanEngineOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LocalFileCalls++;
            var bytes = await File.ReadAllBytesAsync(trustedCanonicalPath, cancellationToken);
            Convert.ToHexStringLower(SHA256.HashData(bytes)).Should().Be(expectedSha256);
            ScanFinding[] findings = string.IsNullOrEmpty(findingId) ? [] : [new ScanFinding(name, findingId)];
            return new ScanEngineResult(name, verdict, expectedLength, "1.0", "1", findings);
        }
    }

    private sealed class SingleReadMemoryStream(byte[] data) : Stream
    {
        private int _pos;

        public long TotalBytesRead { get; private set; }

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
            var available = Math.Min(count, data.Length - _pos);
            if (available <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(data, _pos, buffer, offset, available);
            _pos += available;
            TotalBytesRead += available;
            return available;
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
