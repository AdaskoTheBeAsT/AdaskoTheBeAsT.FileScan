using System;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Represents an active, leased scan job message pulled from a queue, stream, or subscription.
/// </summary>
public interface IScanJobLease : IAsyncDisposable
{
    string DeliveryId { get; }

    int DeliveryCount { get; }

    ScanJob? Job { get; }

    string? ParseFailureReason { get; }

    string? TraceParent { get; }

    string? TraceState { get; }

    TimeSpan? RecommendedRenewInterval { get; }

    Task RenewLockAsync(CancellationToken cancellationToken = default);

    Task CompleteAsync(CancellationToken cancellationToken = default);

    Task AbandonAsync(
        TimeSpan? visibilityDelay = null,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task DeadLetterAsync(
        string reason,
        string? description = null,
        CancellationToken cancellationToken = default);
}
