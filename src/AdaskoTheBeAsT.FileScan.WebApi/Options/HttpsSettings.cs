namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class HttpsSettings
{
    public const string SectionName = "Https";

    public bool EnableHsts { get; set; } = true;

    public bool EnableHttpsRedirection { get; set; } = true;
}
