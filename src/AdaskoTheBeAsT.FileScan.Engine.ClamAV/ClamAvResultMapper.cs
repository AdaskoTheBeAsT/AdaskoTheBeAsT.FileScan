using System.Collections.Generic;
using AdaskoTheBeAsT.ClamAV.Client;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Engine.ClamAV;

internal static class ClamAvResultMapper
{
    public static ScanEngineResult ToScanEngineResult(
        string engineName,
        ClamAvScanResult result)
    {
        var verdict = MapVerdict(result.Verdict);
        var failureCode = MapFailureCode(result.FailureCode);
        var findings = MapFindings(engineName, result.Findings);

        return new ScanEngineResult(
            EngineName: engineName,
            Verdict: verdict,
            ScannedBytes: result.ScannedBytes,
            EngineVersion: result.EngineVersion,
            RulesOrDatabaseVersion: result.SignatureDatabaseVersion,
            Findings: findings,
            FailureCode: failureCode,
            Duration: result.Duration,
            ErrorMessage: result.ErrorMessage);
    }

    public static ScanVerdict MapVerdict(ClamAvScanVerdict verdict) =>
        verdict switch
        {
            ClamAvScanVerdict.Clean => ScanVerdict.Clean,
            ClamAvScanVerdict.Infected => ScanVerdict.Infected,
            ClamAvScanVerdict.Incomplete => ScanVerdict.Incomplete,
            _ => ScanVerdict.Failed,
        };

    public static ScanFailureCode MapFailureCode(ClamAvFailureCode code) =>
        code switch
        {
            ClamAvFailureCode.None => ScanFailureCode.None,
            ClamAvFailureCode.PayloadTooLarge => ScanFailureCode.PayloadTooLarge,
            ClamAvFailureCode.HeuristicsLimitsExceeded => ScanFailureCode.HeuristicsLimitsExceeded,
            ClamAvFailureCode.EncryptedContent => ScanFailureCode.EncryptedContent,
            ClamAvFailureCode.LengthMismatch => ScanFailureCode.LengthMismatch,
            ClamAvFailureCode.InvalidPath => ScanFailureCode.InvalidObjectKey,
            ClamAvFailureCode.FileNotFound => ScanFailureCode.PayloadNotFound,
            ClamAvFailureCode.ScanTimeout => ScanFailureCode.ScanTimeout,
            ClamAvFailureCode.DaemonUnavailable => ScanFailureCode.EngineUnavailable,
            ClamAvFailureCode.ProtocolError => ScanFailureCode.ProtocolError,
            ClamAvFailureCode.AuthenticationFailed => ScanFailureCode.AuthenticationFailed,
            _ => ScanFailureCode.ScanError,
        };

    private static IReadOnlyList<ScanFinding> MapFindings(
        string engineName,
        IReadOnlyList<ClamAvScanFinding> findings)
    {
        if (findings.Count == 0)
        {
            return [];
        }

        var mapped = new ScanFinding[findings.Count];
        for (var i = 0; i < findings.Count; i++)
        {
            var item = findings[i];
            mapped[i] = new ScanFinding(
                EngineName: engineName,
                Identifier: item.SignatureName,
                Namespace: item.Category,
                Tags: item.IsHeuristic ? ["heuristic"] : null);
        }

        return mapped;
    }
}
