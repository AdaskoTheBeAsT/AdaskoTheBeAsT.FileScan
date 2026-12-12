namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class AdminRateLimitRule
{
    public int PermitLimit { get; set; } = 10;

    public int WindowSeconds { get; set; } = 60;

    public int QueueLimit { get; set; }
}
