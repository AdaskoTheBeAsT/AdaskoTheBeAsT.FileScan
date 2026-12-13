using System;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.Messaging.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Adapts a payload-agnostic <see cref="IMessageLease"/> into an <see cref="IScanJobLease"/>.
/// </summary>
public sealed class MessagingScanJobLease : IScanJobLease
{
    private const string DefaultBrokerName = "messaging";
    private readonly IMessageLease _inner;

    public MessagingScanJobLease(
        IMessageLease inner,
        ScanJobSourceMappingOptions? mappingOptions = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;

        if (ScanJobPayloadParser.TryParse(
                inner.Body,
                inner.Headers,
                mappingOptions,
                out var parsedJob,
                out var errorReason))
        {
            Job = parsedJob;
            ParseFailureReason = null;
        }
        else
        {
            Job = null;
            ParseFailureReason = errorReason;
        }
    }

    public string DeliveryId => _inner.DeliveryId;

    public int DeliveryCount => _inner.DeliveryCount;

    public ScanJob? Job { get; }

    public string? ParseFailureReason { get; }

    public string? TraceParent => _inner.TraceParent;

    public string? TraceState => _inner.TraceState;

    public TimeSpan? RecommendedRenewInterval => _inner.RecommendedRenewInterval;

    public async Task RenewLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.RenewLockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? DefaultBrokerName, ex.Message, ex);
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? DefaultBrokerName, ex.Message, ex);
        }
    }

    public async Task AbandonAsync(
        TimeSpan? visibilityDelay = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.AbandonAsync(visibilityDelay, reason, cancellationToken).ConfigureAwait(false);
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? DefaultBrokerName, ex.Message, ex);
        }
    }

    public async Task DeadLetterAsync(
        string reason,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.DeadLetterAsync(reason, description, cancellationToken).ConfigureAwait(false);
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? DefaultBrokerName, ex.Message, ex);
        }
    }

#pragma warning disable IDISP007 // Lease wrapper owns the underlying IMessageLease received from IMessageSource.
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
#pragma warning restore IDISP007
}
