using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Core.Test;

public sealed class StorageBridgeTests
{
    [Fact]
    public async Task StoragePayloadStoreAdapter_StreamsAndDisposesUnderlyingReadResultAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var disposed = false;
        var payload = Encoding.UTF8.GetBytes("hello-layer0-storage");
        var mock = new Mock<IReadStorage>(MockBehavior.Strict);
        mock.SetupGet(s => s.StoreName).Returns("quarantine");
        mock.Setup(s => s.GetMetadataAsync("folder/file.bin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new StorageObjectMetadata(
                    "quarantine",
                    "folder/file.bin",
                    payload.Length,
                    "application/octet-stream",
                    "v1",
                    Sha256: "abc"));
#pragma warning disable IDISP004 // StorageReadResult ownership transfers to adapter stream and is disposed below.
        mock.Setup(s => s.OpenReadAsync(
                It.Is<StorageReadRequest>(r => r.ObjectKey == "folder/file.bin" && r.IfMatch == "v1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StorageReadResult(
                new MemoryStream(payload),
                length: payload.Length,
                version: "v1",
                disposeAsync: () =>
                {
                    disposed = true;
                    return ValueTask.CompletedTask;
                }));
#pragma warning restore IDISP004

        var adapter = new StoragePayloadStoreAdapter(mock.Object);
        adapter.ReadMode.Should().Be(PayloadReadMode.StreamToSpool);
        adapter.TryResolveTrustedLocalPath("folder/file.bin", out var localPath).Should().BeFalse();
        localPath.Should().BeEmpty();

        var meta = await adapter.GetMetadataAsync("folder/file.bin", ct);
        meta.Length.Should().Be(payload.Length);
        meta.Version.Should().Be("v1");
        meta.ContentSha256.Should().Be("abc");

        var (stream, openMeta) = await adapter.OpenReadAsync("folder/file.bin", "v1", ct);
        await using (stream)
        {
            openMeta.Length.Should().Be(payload.Length);
            openMeta.Version.Should().Be("v1");
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            (await reader.ReadToEndAsync(ct)).Should().Be("hello-layer0-storage");
        }

        disposed.Should().BeTrue();
        mock.VerifyAll();
    }

    [Fact]
    public void StoragePayloadStoreAdapter_UsesDirectLocalFilePathWhenLocalStorageAllowsIt()
    {
        var mock = new Mock<ILocalFileStorage>(MockBehavior.Strict);
        mock.SetupGet(s => s.StoreName).Returns("local");
        mock.SetupGet(s => s.SupportsDirectLocalPath).Returns(value: true);
        var resolved = Path.Combine(Path.GetTempPath(), "sample.bin");
        mock.Setup(s => s.TryResolveTrustedLocalPath("sample.bin", out resolved)).Returns(value: true);

        var adapter = new StoragePayloadStoreAdapter(mock.Object);
        adapter.ReadMode.Should().Be(PayloadReadMode.DirectLocalFilePath);
        adapter.TryResolveTrustedLocalPath("sample.bin", out var path).Should().BeTrue();
        path.Should().Be(resolved);
    }

    [Theory]
    [InlineData(StorageError.NotFound, typeof(FileScanPayloadNotFoundException))]
    [InlineData(StorageError.InvalidObjectKey, typeof(FileScanInvalidObjectKeyException))]
    [InlineData(StorageError.PreconditionFailed, typeof(FileScanPayloadVersionMismatchException))]
    [InlineData(StorageError.Unavailable, typeof(FileScanTransientStorageException))]
    public async Task StoragePayloadStoreAdapter_TranslatesStorageExceptionsAsync(
        StorageError error,
        Type expectedException)
    {
        var ct = TestContext.Current.CancellationToken;
        var mock = new Mock<IReadStorage>(MockBehavior.Strict);
        mock.SetupGet(s => s.StoreName).Returns("s1");
        mock.Setup(s => s.OpenReadAsync(It.IsAny<StorageReadRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StorageException(error, "boom", "s1", "k1"));

        var adapter = new StoragePayloadStoreAdapter(mock.Object);
        var act = () => adapter.OpenReadAsync("k1", "v1", ct);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(expectedException);
    }

    [Fact]
    public async Task PayloadStoreResolverAndPostScanTagAction_AutoDiscoverLayer0StorageServicesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        IReadOnlyDictionary<string, string>? capturedTags = null;
        string? capturedVersion = null;
        var mock = new Mock<IReadStorage>(MockBehavior.Strict);
        var tagMock = mock.As<IObjectTagStorage>();
        mock.SetupGet(s => s.StoreName).Returns("cloud-q");
        tagMock.SetupGet(s => s.StoreName).Returns("cloud-q");
        tagMock.Setup(s => s.SetTagsAsync(
                "doc.pdf",
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                "v2",
                It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyDictionary<string, string>, string?, CancellationToken>((
                _,
                tags,
                version,
                _) =>
            {
                capturedTags = tags;
                capturedVersion = version;
            })
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddFileScanWorkerPipeline();
        services.AddSingleton(mock.Object);
        services.AddSingleton(tagMock.Object);
        services.AddStorageObjectTagPostScanAction(
            new StorageObjectTagPostScanActionOptions
            {
                Enabled = true,
                StoreName = "cloud-q",
            });

        await using var sp = services.BuildServiceProvider();
        var resolver = sp.GetRequiredService<IPayloadStoreResolver>();
        resolver.TryGetStore("cloud-q", out var resolved).Should().BeTrue();
        resolved.Should().BeOfType<StoragePayloadStoreAdapter>();

        var action = sp.GetRequiredService<IPostScanAction>();
        action.CanHandle("cloud-q").Should().BeTrue();
        var job = new ScanJob
        {
            JobId = "j1",
            StoreName = "cloud-q",
            ObjectKey = "doc.pdf",
        };
        var result = new ScanJobResult
        {
            JobId = "j1",
            StoreName = "cloud-q",
            ObjectKey = "doc.pdf",
            Verdict = ScanVerdict.Clean,
            ScannedBytes = 10,
            Engines =
            [
                new ScanEngineResult(
                    EngineName: "yarax",
                    Verdict: ScanVerdict.Clean,
                    ScannedBytes: 10,
                    EngineVersion: "1.0",
                    RulesOrDatabaseVersion: "v1",
                    Findings: [],
                    FailureCode: ScanFailureCode.None,
                    Duration: TimeSpan.FromMilliseconds(5)),
            ],
            CompletedAtUtc = new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
            ScannedVersion = "v2",
        };

        await action.ExecuteAsync(job, result, ct);

        capturedVersion.Should().Be("v2");
        capturedTags.Should().NotBeNull();
        capturedTags[BrokerHeaderNames.Verdict].Should().Be("clean");
        capturedTags[BrokerHeaderNames.ScannedAtUtc].Should().Be("2026-04-17T12:00:00Z");
        capturedTags[BrokerHeaderNames.EngineVersions].Should().Contain("yarax");
    }
}
