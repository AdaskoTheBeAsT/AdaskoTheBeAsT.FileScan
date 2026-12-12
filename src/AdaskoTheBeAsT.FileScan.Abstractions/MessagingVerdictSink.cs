using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Adapts any payload-agnostic <see cref="IMessagePublisher"/> into a FileScan <see cref="IVerdictSink"/>.
/// </summary>
public sealed class MessagingVerdictSink : IVerdictSink
{
    private readonly IMessagePublisher _publisher;

    public MessagingVerdictSink(IMessagePublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        _publisher = publisher;
    }

    public string SinkName => _publisher.PublisherName;

    public async Task PublishAsync(
        ScanJobResult result,
        VerdictPublishContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var verdictText = result.Verdict.ToString().ToLowerInvariant();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BrokerHeaderNames.Verdict] = verdictText,
            [BrokerHeaderNames.StoreName] = result.StoreName,
            [BrokerHeaderNames.JobId] = result.JobId,
            [BrokerHeaderNames.ScannedAtUtc] = result.CompletedAtUtc.UtcDateTime.ToString(
                "yyyy-MM-ddTHH:mm:ssZ",
                CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrWhiteSpace(result.CorrelationId))
        {
            headers[BrokerHeaderNames.CorrelationId] = result.CorrelationId;
        }

        var engineVersions = result.GetEngineVersionsSummary();
        if (!string.IsNullOrWhiteSpace(engineVersions))
        {
            headers[BrokerHeaderNames.EngineVersions] = engineVersions;
        }

        var message = new OutboundMessage
        {
            Body = ScanJobSerializer.SerializeResultToUtf8Bytes(result),
            MessageId = result.JobId,
            CorrelationId = result.CorrelationId,
            Subject = verdictText,
            ContentType = "application/json",
            PartitionKey = result.JobId,
            TraceParent = context?.TraceParent,
            TraceState = context?.TraceState,
            Headers = headers,
        };

        try
        {
            await _publisher.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? _publisher.PublisherName, ex.Message, ex);
        }
    }
}
