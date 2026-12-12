using System.Collections.Generic;

namespace AdaskoTheBeAsT.FileScan.WebApi.Options;

public sealed class ForwardedHeadersSettings
{
    public const string SectionName = "ForwardedHeaders";

    public bool Enabled { get; set; }

    public int ForwardLimit { get; set; } = 1;

    public IList<string> KnownProxies { get; } = [];

    public IList<string> KnownNetworks { get; } = [];
}
