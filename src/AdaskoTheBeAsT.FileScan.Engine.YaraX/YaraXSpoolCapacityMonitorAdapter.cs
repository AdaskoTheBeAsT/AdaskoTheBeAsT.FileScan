using System;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.YaraX.Interop;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX;

/// <summary>
/// Bridges YARA-X's internal <see cref="IYaraXSpoolCapacityMonitor"/> into FileScan's engine-agnostic
/// <see cref="ISpoolCapacityMonitor"/> for worker admission backpressure.
/// </summary>
public sealed class YaraXSpoolCapacityMonitorAdapter(IYaraXSpoolCapacityMonitor inner) : ISpoolCapacityMonitor
{
    private readonly IYaraXSpoolCapacityMonitor _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public long SpoolBudgetBytes => _inner.SpoolBudgetBytes;

    public long AvailableSpoolBytes => _inner.AvailableSpoolBytes;

    public int ActiveSpools => _inner.ActiveSpools;

    public int MaxConcurrentSpools => _inner.MaxConcurrentSpools;

    public bool HasCapacity(long requiredBytes) => _inner.HasCapacity(requiredBytes);
}
