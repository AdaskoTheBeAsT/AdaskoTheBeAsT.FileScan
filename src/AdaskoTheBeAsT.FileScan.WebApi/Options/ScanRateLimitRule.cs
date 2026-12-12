namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class ScanRateLimitRule
{
    public int PermitLimit { get; set; } = 120;

    public int WindowSeconds { get; set; } = 60;

    public int ConcurrencyLimit { get; set; } = 16;

    public int QueueLimit { get; set; } = 8;
}
