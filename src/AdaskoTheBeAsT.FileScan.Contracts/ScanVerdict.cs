using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Normalized fail-closed scan verdict across all scan engines.
/// Strict aggregation precedence: <see cref="Infected"/> &gt; <see cref="Incomplete"/> &gt; <see cref="Failed"/> &gt; <see cref="Clean"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScanVerdict>))]
public enum ScanVerdict
{
    Clean = 0,
    Infected = 1,
    Incomplete = 2,
    Failed = 3,
}
