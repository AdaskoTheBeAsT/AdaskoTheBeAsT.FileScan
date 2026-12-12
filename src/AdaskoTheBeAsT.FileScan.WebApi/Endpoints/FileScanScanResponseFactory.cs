using System;
using AdaskoTheBeAsT.FileScan.Abstractions;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.WebApi.Endpoints;

internal static class FileScanScanResponseFactory
{
    public static ScanResponse ToScanResponse(ScanEngineResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new ScanResponse
        {
            Verdict = result.Verdict,
            ScannedBytes = result.ScannedBytes,
            DurationMilliseconds = result.Duration.TotalMilliseconds,
            Engines = ScanVerdictPrecedence.FlattenResults(result),
            FailureCode = result.FailureCode,
            ErrorMessage = result.ErrorMessage,
        };
    }
}
