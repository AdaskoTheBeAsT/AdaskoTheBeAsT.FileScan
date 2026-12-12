using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AdaskoTheBeAsT.FileScan.Contracts;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// AOT-safe JSON serialization helpers for <see cref="ScanJob"/> and <see cref="ScanJobResult"/>.
/// </summary>
public static class ScanJobSerializer
{
    public static bool TryDeserializeJob(
        string payloadJson,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            job = null;
            errorReason = "Scan job payload is empty.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                payloadJson,
                FileScanJsonSerializerContext.Default.ScanJob);
            if (parsed is null)
            {
                job = null;
                errorReason = "Scan job JSON deserialized to null.";
                return false;
            }

            job = parsed;
            errorReason = null;
            return true;
        }
        catch (JsonException ex)
        {
            job = null;
            errorReason = $"Invalid scan job JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryDeserializeJob(
        ReadOnlySpan<byte> utf8Payload,
        [NotNullWhen(true)] out ScanJob? job,
        out string? errorReason)
    {
        if (utf8Payload.IsEmpty)
        {
            job = null;
            errorReason = "Scan job payload is empty.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                utf8Payload,
                FileScanJsonSerializerContext.Default.ScanJob);
            if (parsed is null)
            {
                job = null;
                errorReason = "Scan job JSON deserialized to null.";
                return false;
            }

            job = parsed;
            errorReason = null;
            return true;
        }
        catch (JsonException ex)
        {
            job = null;
            errorReason = $"Invalid scan job JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryDeserializeResult(
        string payloadJson,
        [NotNullWhen(true)] out ScanJobResult? result,
        out string? errorReason)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            result = null;
            errorReason = "Scan job result payload is empty.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                payloadJson,
                FileScanJsonSerializerContext.Default.ScanJobResult);
            if (parsed is null)
            {
                result = null;
                errorReason = "Scan job result JSON deserialized to null.";
                return false;
            }

            result = parsed;
            errorReason = null;
            return true;
        }
        catch (JsonException ex)
        {
            result = null;
            errorReason = $"Invalid scan job result JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryDeserializeResult(
        ReadOnlySpan<byte> utf8Payload,
        [NotNullWhen(true)] out ScanJobResult? result,
        out string? errorReason)
    {
        if (utf8Payload.IsEmpty)
        {
            result = null;
            errorReason = "Scan job result payload is empty.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                utf8Payload,
                FileScanJsonSerializerContext.Default.ScanJobResult);
            if (parsed is null)
            {
                result = null;
                errorReason = "Scan job result JSON deserialized to null.";
                return false;
            }

            result = parsed;
            errorReason = null;
            return true;
        }
        catch (JsonException ex)
        {
            result = null;
            errorReason = $"Invalid scan job result JSON: {ex.Message}";
            return false;
        }
    }

    public static string SerializeJob(ScanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return JsonSerializer.Serialize(job, FileScanJsonSerializerContext.Default.ScanJob);
    }

    public static byte[] SerializeJobToUtf8Bytes(ScanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return JsonSerializer.SerializeToUtf8Bytes(job, FileScanJsonSerializerContext.Default.ScanJob);
    }

    public static string SerializeResult(ScanJobResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.Serialize(result, FileScanJsonSerializerContext.Default.ScanJobResult);
    }

    public static byte[] SerializeResultToUtf8Bytes(ScanJobResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.SerializeToUtf8Bytes(result, FileScanJsonSerializerContext.Default.ScanJobResult);
    }
}
