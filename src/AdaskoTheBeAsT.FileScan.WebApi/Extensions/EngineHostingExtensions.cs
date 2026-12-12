using System;
using System.Collections.Generic;
using System.Linq;
using AdaskoTheBeAsT.FileScan.Engine.Composite;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
#if FILESCAN_INCLUDE_ENGINE_CLAMAV
using AdaskoTheBeAsT.FileScan.Engine.ClamAV;
#endif
#if FILESCAN_INCLUDE_ENGINE_YARAX
using AdaskoTheBeAsT.FileScan.Engine.YaraX;
using AdaskoTheBeAsT.YaraX.Interop;
#endif
#if FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
using AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;
#endif
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class EngineHostingExtensions
{
    public static HashSet<string> ResolveEnabledEngines(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new ScanEnginesHostOptions();
        configuration.GetSection(ScanEnginesHostOptions.SectionName).Bind(options);

        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in options.Enabled.Where(static e => !string.IsNullOrWhiteSpace(e)))
        {
            enabled.Add(raw.Trim());
        }

        if (enabled.Count > 0)
        {
            return enabled;
        }

#if FILESCAN_INCLUDE_ENGINE_YARAX
        enabled.Add("yarax");
#endif
#if FILESCAN_INCLUDE_ENGINE_CLAMAV
        enabled.Add("clamav");
#endif
#if !FILESCAN_INCLUDE_ENGINE_YARAX && FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
        enabled.Add("yarax-remote");
#endif
        return enabled;
    }

    public static HashSet<string> AddConfiguredScanEngines(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var enabled = ResolveEnabledEngines(builder.Configuration);
        var registeredCount = 0;

#if FILESCAN_INCLUDE_ENGINE_YARAX
        if (enabled.Contains("yarax"))
        {
            builder.Services.AddOptions<YaraXConfiguration>()
                .BindConfiguration(nameof(YaraXConfiguration));
            builder.Services.AddFileScanYaraXEngine(builder.Configuration, nameof(YaraXConfiguration));
            registeredCount++;
        }
#endif

#if FILESCAN_INCLUDE_ENGINE_YARAX_REMOTE
        if (enabled.Contains("yarax-remote"))
        {
            builder.Services.AddFileScanYaraXRemoteEngine(builder.Configuration);
            registeredCount++;
        }
#endif

#if FILESCAN_INCLUDE_ENGINE_CLAMAV
        if (enabled.Contains("clamav"))
        {
            builder.Services.AddFileScanClamAvEngine(builder.Configuration);
            registeredCount++;
        }
#endif

        if (registeredCount == 0)
        {
            throw new InvalidOperationException(
                "No scan engine was enabled. Ensure FileScanEngines:Enabled matches the compiled ScanEngines build flag.");
        }

        if (registeredCount > 1)
        {
            builder.Services.AddFileScanCompositeEngine(builder.Configuration);
        }

        return enabled;
    }
}
