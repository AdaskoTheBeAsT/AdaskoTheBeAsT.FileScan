namespace AdaskoTheBeAsT.FileScan.WebApi.Security;

public static class FileScanAuthConstants
{
    public const string ScanPolicy = "FileScanScan";

    public const string AdminPolicy = "FileScanAdmin";

    public const string ScanRateLimitPolicy = "FileScanScanPolicy";

    public const string AdminRateLimitPolicy = "FileScanAdminPolicy";

    public const string CorsPolicyName = "FileScanConfiguredCors";

    public const string CorrelationIdHeaderName = "X-Correlation-ID";

    public const string CorrelationIdItemKey = "FileScan.CorrelationId";

    public const string CallerOidItemKey = "FileScan.CallerOid";

    public const string CallerAppIdItemKey = "FileScan.CallerAppId";

    public const string CallerTenantIdItemKey = "FileScan.CallerTenantId";

    public const string CallerIdTypeItemKey = "FileScan.CallerIdType";
}
