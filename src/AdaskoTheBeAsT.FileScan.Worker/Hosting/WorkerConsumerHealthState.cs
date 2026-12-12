using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AdaskoTheBeAsT.FileScan.Worker.Hosting;

public sealed class WorkerConsumerHealthState
{
    private readonly ConcurrentDictionary<string, int> _consecutiveFailuresBySource =
        new(StringComparer.OrdinalIgnoreCase);

    private long _inFlightJobs;
    private long _processedJobs;

    public long InFlightJobs => Interlocked.Read(ref _inFlightJobs);

    public long ProcessedJobs => Interlocked.Read(ref _processedJobs);

    public void RecordSourceReceiveSuccess(string sourceName) => _consecutiveFailuresBySource[sourceName] = 0;

    public int RecordSourceReceiveFailure(string sourceName) =>
        _consecutiveFailuresBySource.AddOrUpdate(
            sourceName,
            1,
            static (
                _,
                current) => current + 1);

    public void IncrementInFlight() => Interlocked.Increment(ref _inFlightJobs);

    public void DecrementInFlightAndRecordProcessed()
    {
        Interlocked.Decrement(ref _inFlightJobs);
        Interlocked.Increment(ref _processedJobs);
    }

    public IReadOnlyList<string> GetUnhealthySources(int failureThreshold)
    {
        var threshold = Math.Max(1, failureThreshold);
        return _consecutiveFailuresBySource
            .Where(pair => pair.Value >= threshold)
            .Select(static pair => pair.Key)
            .ToArray();
    }
}
