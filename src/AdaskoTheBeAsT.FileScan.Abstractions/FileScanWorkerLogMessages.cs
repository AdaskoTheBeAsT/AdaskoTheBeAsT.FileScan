using System;
using Microsoft.Extensions.Logging;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

internal static partial class FileScanWorkerLogMessages
{
    [LoggerMessage(
        EventId = 6001,
        Level = LogLevel.Warning,
        Message = "Dead-lettering delivery '{DeliveryId}' due to {Reason}.")]
    public static partial void LogDeadLetteringDelivery(
        ILogger logger,
        string deliveryId,
        string reason);

    [LoggerMessage(
        EventId = 6002,
        Level = LogLevel.Warning,
        Message =
            "Abandoning delivery '{DeliveryId}' (attempt {DeliveryCount}/{MaxDeliveryCount}) with delay {DelaySeconds}s due to transient fault: {Reason}.")]
    public static partial void LogAbandoningDelivery(
        ILogger logger,
        string deliveryId,
        int deliveryCount,
        int maxDeliveryCount,
        double delaySeconds,
        string reason);

    [LoggerMessage(
        EventId = 6003,
        Level = LogLevel.Warning,
        Message = "Lock renewal failed for delivery '{DeliveryId}'.")]
    public static partial void LogLockRenewalFailed(
        ILogger logger,
        string deliveryId,
        Exception exception);

    [LoggerMessage(
        EventId = 6004,
        Level = LogLevel.Warning,
        Message =
            "Optional post-scan action '{ActionName}' failed for job '{JobId}' on store '{StoreName}'; continuing with verdict publication.")]
    public static partial void LogPostScanActionWarning(
        ILogger logger,
        string actionName,
        string jobId,
        string storeName,
        Exception exception);

    [LoggerMessage(
        EventId = 6005,
        Level = LogLevel.Warning,
        Message =
            "Publishing verdict for job '{JobId}' to sink '{SinkName}' failed transiently; abandoning lease so verdict is not lost.")]
    public static partial void LogVerdictPublishFailed(
        ILogger logger,
        string jobId,
        string sinkName,
        Exception exception);
}
