using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;
using AwesomeAssertions;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.Core.Test;

public sealed class MessagingBridgeAndParserTests
{
    [Fact]
    public void AzureBlobCreatedEventParser_ParsesEventGridArrayAndMapsContainer()
    {
        const string payload = """
                               [
                                 {
                                   "id": "evt-az-1",
                                   "eventType": "Microsoft.Storage.BlobCreated",
                                   "data": {
                                     "url": "https://acct.blob.core.windows.net/uploads/folder/doc%201.pdf",
                                     "eTag": "\"0x8DC\"",
                                     "contentLength": 4096
                                   }
                                 }
                               ]
                               """;

        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["uploads"] = "quarantine-az",
        };

        var parsed = AzureBlobCreatedEventParser.TryParse(
            payload,
            defaultStoreName: null,
            containerStoreMappings: mappings,
            defaultReplySinkName: "verdicts",
            out var job,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        job!.JobId.Should().Be("evt-az-1");
        job.StoreName.Should().Be("quarantine-az");
        job.ObjectKey.Should().Be("folder/doc 1.pdf");
        job.ExpectedVersion.Should().Be("\"0x8DC\"");
        job.ExpectedLength.Should().Be(4096);
        job.ReplySinkName.Should().Be("verdicts");
    }

    [Fact]
    public void AwsS3EventNotificationParser_UnwrapsSnsEnvelopeAndDecodesKey()
    {
        const string innerS3 = """
                               {
                                 "Records": [
                                   {
                                     "eventName": "ObjectCreated:Put",
                                     "s3": {
                                       "bucket": { "name": "incoming-bucket" },
                                       "object": {
                                         "key": "dir/hello+world%21.bin",
                                         "size": 128,
                                         "versionId": "v123",
                                         "sequencer": "seq-1"
                                       }
                                     }
                                   }
                                 ]
                               }
                               """;

        var snsEnvelope = $$"""
                            {
                              "Type": "Notification",
                              "Message": {{System.Text.Json.JsonSerializer.Serialize(innerS3)}}
                            }
                            """;

        var parsed = AwsS3EventNotificationParser.TryParse(
            snsEnvelope,
            defaultStoreName: "s3-store",
            bucketStoreMappings: null,
            defaultReplySinkName: "sns-verdicts",
            out var job,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        job!.JobId.Should().Be("seq-1");
        job.StoreName.Should().Be("s3-store");
        job.ObjectKey.Should().Be("dir/hello world!.bin");
        job.ExpectedVersion.Should().Be("v123");
        job.ExpectedLength.Should().Be(128);
        job.ReplySinkName.Should().Be("sns-verdicts");
    }

    [Fact]
    public void GcsObjectFinalizeEventParser_ParsesAttributesAndPayload()
    {
        const string payload = """{"bucket":"gcs-in","name":"docs/a.txt","generation":"999","size":"512"}""";
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eventType"] = "OBJECT_FINALIZE",
            ["notificationConfig"] = "notif-42",
        };

        var parsed = GcsObjectFinalizeEventParser.TryParse(
            payload,
            attributes,
            defaultStoreName: "gcs-store",
            bucketStoreMappings: null,
            defaultReplySinkName: "pubsub-verdicts",
            out var job,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        job!.JobId.Should().Be("notif-42");
        job.StoreName.Should().Be("gcs-store");
        job.ObjectKey.Should().Be("docs/a.txt");
        job.ExpectedVersion.Should().Be("999");
        job.ExpectedLength.Should().Be(512);
    }

    [Fact]
    public async Task MessagingScanJobSourceAndVerdictSink_BridgeLayer0ContractsAndErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var expectedJob = new ScanJob
        {
            JobId = "job-bridge-1",
            CorrelationId = "corr-1",
            StoreName = "dropzone",
            ObjectKey = "file.bin",
        };

        var innerLease = new Mock<IMessageLease>(MockBehavior.Strict);
        innerLease.SetupGet(l => l.DeliveryId).Returns("del-1");
        innerLease.SetupGet(l => l.DeliveryCount).Returns(2);
        innerLease.SetupGet(l => l.Body).Returns(ScanJobSerializer.SerializeJobToUtf8Bytes(expectedJob));
        innerLease.SetupGet(l => l.Headers).Returns(new Dictionary<string, string>(StringComparer.Ordinal));
        innerLease.SetupGet(l => l.TraceParent).Returns("00-abc-def-01");
        innerLease.SetupGet(l => l.TraceState).Returns("vendor=1");
        innerLease.SetupGet(l => l.RecommendedRenewInterval).Returns(TimeSpan.FromSeconds(15));
        innerLease.Setup(l => l.CompleteAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        innerLease.Setup(l => l.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var innerSource = new Mock<IMessageSource>(MockBehavior.Strict);
        innerSource.SetupGet(s => s.SourceName).Returns("kafka-in");
        innerSource
            .Setup(s => s.ReceiveAsync(4, TimeSpan.FromSeconds(5), ct))
            .ReturnsAsync([innerLease.Object]);

        var jobSource = new MessagingScanJobSource(
            innerSource.Object,
            new ScanJobSourceMappingOptions
            {
                DefaultReplySinkName = "verdict-out",
            });

        var leases = await jobSource.ReceiveAsync(4, TimeSpan.FromSeconds(5), ct);
        leases.Should().ContainSingle();
        var lease = leases[0];
        try
        {
            lease.Job.Should().NotBeNull();
            lease.Job.JobId.Should().Be("job-bridge-1");
            lease.Job.ReplySinkName.Should().Be("verdict-out");
            lease.TraceParent.Should().Be("00-abc-def-01");
            await lease.CompleteAsync(ct);
        }
        finally
        {
#pragma warning disable IDISP007 // Test owns the leased instance returned by ReceiveAsync.
            await lease.DisposeAsync();
#pragma warning restore IDISP007
        }

        OutboundMessage? published = null;
        var innerPublisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        innerPublisher.SetupGet(p => p.PublisherName).Returns("verdict-out");
        innerPublisher
            .Setup(p => p.PublishAsync(It.IsAny<OutboundMessage>(), ct))
            .Callback<OutboundMessage, CancellationToken>((
                m,
                _) => published = m)
            .Returns(Task.CompletedTask);

        var resolver = new VerdictSinkResolver([], options: null, messagePublishers: [innerPublisher.Object]);
        var sink = resolver.GetRequiredSink("verdict-out");
        var result = new ScanJobResult
        {
            JobId = "job-bridge-1",
            CorrelationId = "corr-1",
            StoreName = "dropzone",
            ObjectKey = "file.bin",
            Verdict = ScanVerdict.Clean,
            CompletedAtUtc = DateTimeOffset.UtcNow,
        };

        await sink.PublishAsync(result, new VerdictPublishContext("00-abc-def-01", "vendor=1"), ct);

        published.Should().NotBeNull();
        published.MessageId.Should().Be("job-bridge-1");
        published.Subject.Should().Be("clean");
        published.TraceParent.Should().Be("00-abc-def-01");
        published.Headers![BrokerHeaderNames.Verdict].Should().Be("clean");
        Encoding.UTF8.GetString(published.Body.Span).Should().Contain("job-bridge-1");

        var failingPublisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        failingPublisher.SetupGet(p => p.PublisherName).Returns("failing-out");
        failingPublisher
            .Setup(p => p.PublishAsync(It.IsAny<OutboundMessage>(), ct))
            .ThrowsAsync(new TransientBrokerException("kafka", "broker down"));

        var failingSink = new MessagingVerdictSink(failingPublisher.Object);
        var act = () => failingSink.PublishAsync(result, context: null, ct);
        await act.Should().ThrowAsync<FileScanTransientBrokerException>();
    }
}
