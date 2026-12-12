using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Broker-agnostic queue, stream, or subscription source that delivers leased <see cref="IScanJobLease"/> instances.
/// </summary>
public interface IScanJobSource
{
    string SourceName { get; }

    Task<IReadOnlyList<IScanJobLease>> ReceiveAsync(
        int maxMessages,
        TimeSpan maxWaitTime,
        CancellationToken cancellationToken = default);
}
