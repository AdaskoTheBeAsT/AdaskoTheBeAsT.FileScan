using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class CorsSettings
{
    public const string SectionName = "Cors";

    public bool Enabled { get; set; }

    public IList<string> AllowedOrigins { get; } = [];

    public bool AllowCredentials { get; set; }

    public IList<string> AllowedMethods { get; set; } = ["GET", "POST"];

    public IList<string> AllowedHeaders { get; set; } = ["Authorization", "Content-Type", "X-Correlation-ID"];
}
