namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class AuthenticationSettings
{
    public const string SectionName = "Authentication";

    public bool Enabled { get; set; } = true;

    public bool EnableTokenBlacklist { get; set; }
}
