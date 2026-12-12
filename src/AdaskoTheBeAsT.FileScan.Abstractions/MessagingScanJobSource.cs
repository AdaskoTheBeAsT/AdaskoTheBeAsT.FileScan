using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Messaging.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Adapts any payload-agnostic <see cref="IMessageSource"/> into a FileScan <see cref="IScanJobSource"/>.
/// </summary>
public sealed class MessagingScanJobSource : IScanJobSource
{
    private readonly IMessageSource _inner;
    private readonly ScanJobSourceMappingOptions? _mappingOptions;

    public MessagingScanJobSource(
        IMessageSource inner,
        ScanJobSourceMappingOptions? mappingOptions = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _mappingOptions = mappingOptions;
    }

    public string SourceName => _inner.SourceName;

    public async Task<IReadOnlyList<IScanJobLease>> ReceiveAsync(
        int maxMessages,
        TimeSpan maxWaitTime,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var leases = await _inner
                .ReceiveAsync(maxMessages, maxWaitTime, cancellationToken)
                .ConfigureAwait(false);
            if (leases.Count == 0)
            {
                return [];
            }

            var adapted = new IScanJobLease[leases.Count];
            for (var i = 0; i < leases.Count; i++)
            {
                adapted[i] = new MessagingScanJobLease(leases[i], _mappingOptions);
            }

            return adapted;
        }
        catch (TransientBrokerException ex)
        {
            throw new FileScanTransientBrokerException(ex.BrokerName ?? _inner.SourceName, ex.Message, ex);
        }
    }
}
