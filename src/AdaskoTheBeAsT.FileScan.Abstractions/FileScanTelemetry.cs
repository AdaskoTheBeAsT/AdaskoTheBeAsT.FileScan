using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Standard <see cref="System.Diagnostics.ActivitySource"/> and <see cref="System.Diagnostics.Metrics.Meter"/>
/// instrumentation for FileScan operations with zero OpenTelemetry package dependency.
/// </summary>
public static class FileScanTelemetry
{
    public const string ActivitySourceName = "AdaskoTheBeAsT.FileScan";

    public const string MeterName = "AdaskoTheBeAsT.FileScan";

    private const string OutcomeTag = "outcome";

    private static readonly string InstrumentVersion =
        typeof(FileScanTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? typeof(FileScanTelemetry).Assembly.GetName().Version?.ToString()
        ?? "1.0.0";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, InstrumentVersion);

    internal static readonly Meter Meter = new(MeterName, InstrumentVersion);

    internal static readonly Counter<long> ScansTotal = Meter.CreateCounter<long>(
        name: "filescan.scans.total",
        unit: "{scan}",
        description: "Total number of FileScan engine scan operations by engine and verdict.");

    internal static readonly Histogram<double> ScanDurationMilliseconds = Meter.CreateHistogram<double>(
        name: "filescan.scan.duration",
        unit: "ms",
        description: "Duration of FileScan engine scan operations in milliseconds.");

    internal static readonly Histogram<long> ScanBytes = Meter.CreateHistogram<long>(
        name: "filescan.scan.bytes",
        unit: "By",
        description: "Size of payloads scanned by FileScan in bytes.");

    internal static readonly Counter<long> JobsTotal = Meter.CreateCounter<long>(
        name: "filescan.jobs.total",
        unit: "{job}",
        description: "Total number of async FileScan jobs processed by outcome.");

    internal static readonly Histogram<double> JobDurationMilliseconds = Meter.CreateHistogram<double>(
        name: "filescan.job.duration",
        unit: "ms",
        description: "End-to-end duration of async FileScan jobs in milliseconds.");

    internal static readonly Counter<long> VerdictsPublishedTotal = Meter.CreateCounter<long>(
        name: "filescan.verdicts.published.total",
        unit: "{verdict}",
        description: "Total number of FileScan job verdict publish attempts by sink and outcome.");

    public static Activity? StartJobActivity(
        string operationName,
        string? traceParent = null,
        string? traceState = null,
        string? jobId = null,
        string? correlationId = null,
        string? storeName = null)
    {
        var hasParent = !string.IsNullOrWhiteSpace(traceParent)
                        && ActivityContext.TryParse(traceParent.Trim(), traceState, out var parentContext);
        var activity = hasParent
            ? ActivitySource.StartActivity(operationName, ActivityKind.Consumer, parentContext)
            : ActivitySource.StartActivity(operationName, ActivityKind.Consumer);

        if (activity is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            activity.SetTag("filescan.job.id", jobId);
        }

        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            activity.SetTag("filescan.correlation.id", correlationId);
        }

        if (!string.IsNullOrWhiteSpace(storeName))
        {
            activity.SetTag("filescan.store.name", storeName);
        }

        return activity;
    }

    public static Activity? StartEngineScanActivity(
        string engineName,
        long? expectedBytes = null)
    {
        var activity = ActivitySource.StartActivity("filescan.engine.scan", ActivityKind.Internal);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("filescan.engine.name", engineName);
        if (expectedBytes.HasValue)
        {
            activity.SetTag("filescan.scan.bytes", expectedBytes.Value);
        }

        return activity;
    }

    public static void RecordEngineScanResult(
        Activity? activity,
        ScanEngineResult result)
    {
        var tags = new TagList
        {
            {
                "engine", result.EngineName
            },
            {
                "verdict", result.Verdict.ToString()
            },
            {
                "failure_code", result.FailureCode.ToString()
            },
        };

        ScansTotal.Add(1, tags);
        ScanDurationMilliseconds.Record(result.Duration.TotalMilliseconds, tags);
        if (result.ScannedBytes >= 0)
        {
            ScanBytes.Record(result.ScannedBytes, tags);
        }

        if (activity is null)
        {
            return;
        }

        activity.SetTag("filescan.verdict", result.Verdict.ToString());
        activity.SetTag("filescan.failure_code", result.FailureCode.ToString());
        activity.SetTag("filescan.scan.bytes", result.ScannedBytes);
        activity.SetTag("filescan.findings.count", result.Findings.Count);
        if (!string.IsNullOrWhiteSpace(result.RulesOrDatabaseVersion))
        {
            activity.SetTag("filescan.engine.rules_version", result.RulesOrDatabaseVersion);
        }

        activity.SetStatus(
            result.Verdict == ScanVerdict.Failed ? ActivityStatusCode.Error : ActivityStatusCode.Ok,
            result.Verdict.ToString());
    }

    public static Activity? StartVerdictPublishActivity(
        string sinkName,
        string jobId,
        ScanVerdict verdict)
    {
        var activity = ActivitySource.StartActivity("filescan.verdict.publish", ActivityKind.Producer);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("filescan.sink.name", sinkName);
        activity.SetTag("filescan.job.id", jobId);
        activity.SetTag("filescan.verdict", verdict.ToString());
        return activity;
    }

    public static (string? TraceParent, string? TraceState) ExtractTraceContext(Activity? activity = null)
    {
        var current = activity ?? Activity.Current;
        if (current is null)
        {
            return (null, null);
        }

        var traceParent = !string.IsNullOrWhiteSpace(current.Id) ? current.Id : null;
        var traceState = !string.IsNullOrWhiteSpace(current.TraceStateString) ? current.TraceStateString : null;
        return (traceParent, traceState);
    }

    public static void RecordJobOutcome(
        Activity? activity,
        string jobOutcome,
        double durationMilliseconds,
        ScanVerdict? verdict = null,
        string? failureCode = null)
    {
        if (activity is not null)
        {
            if (verdict.HasValue)
            {
                activity.SetTag("filescan.verdict", verdict.Value.ToString());
            }

            if (!string.IsNullOrWhiteSpace(failureCode))
            {
                activity.SetTag("filescan.failure_code", failureCode);
            }

            var isError = string.Equals(jobOutcome, "failed", System.StringComparison.Ordinal)
                          || string.Equals(jobOutcome, "dead_lettered", System.StringComparison.Ordinal)
                          || string.Equals(jobOutcome, "retried", System.StringComparison.Ordinal);
            activity.SetStatus(isError ? ActivityStatusCode.Error : ActivityStatusCode.Ok, jobOutcome);
        }

        var tag = new KeyValuePair<string, object?>(OutcomeTag, jobOutcome);
        JobsTotal.Add(1, tag);
        JobDurationMilliseconds.Record(durationMilliseconds, tag);
    }

    public static void RecordVerdictPublished(
        Activity? activity,
        string sinkName,
        bool succeeded)
    {
        var publishOutcome = succeeded ? "success" : "error";
        if (activity is not null)
        {
            activity.SetStatus(succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error, publishOutcome);
        }

        VerdictsPublishedTotal.Add(
            1,
            new KeyValuePair<string, object?>("sink", sinkName),
            new KeyValuePair<string, object?>(OutcomeTag, publishOutcome));
    }
}
