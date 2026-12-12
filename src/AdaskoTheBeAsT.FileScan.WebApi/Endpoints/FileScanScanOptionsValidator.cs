using System;
using System.Globalization;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.WebApi.Options;

namespace AdaskoTheBeAsT.FileScan.WebApi.Endpoints;

internal static class FileScanScanOptionsValidator
{
    public static string? Validate(
        ScanEngineOptions? options,
        FileScanWebApiOptions config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (options is null)
        {
            return null;
        }

        if (options.TimeoutSeconds.HasValue
            && (options.TimeoutSeconds.Value <= 0
                || options.TimeoutSeconds.Value > config.MaxAllowedTimeoutSeconds))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"TimeoutSeconds must be between 1 and {config.MaxAllowedTimeoutSeconds}.");
        }

        if (options.MaxMatchesPerPattern.HasValue
            && (options.MaxMatchesPerPattern.Value <= 0
                || options.MaxMatchesPerPattern.Value > config.MaxAllowedMatchesPerPattern))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"MaxMatchesPerPattern must be between 1 and {config.MaxAllowedMatchesPerPattern}.");
        }

        return null;
    }
}
