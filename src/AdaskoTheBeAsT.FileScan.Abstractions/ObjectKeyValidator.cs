using System;
using System.Globalization;
using System.Linq;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Shared object-key validation rules for remote cloud payload stores (Azure Blob, Amazon S3, Google Cloud Storage).
/// Rejects empty keys, control characters, path-traversal segments, and overly long keys.
/// </summary>
public static class ObjectKeyValidator
{
    public const int DefaultMaxKeyLength = 1024;

    public static string ValidateAndNormalize(
        string storeName,
        string? objectKey,
        int maxLength = DefaultMaxKeyLength)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            throw new FileScanInvalidObjectKeyException(
                storeName,
                objectKey ?? string.Empty,
                "ObjectKey cannot be empty or whitespace.");
        }

        var normalized = objectKey.Trim();
        if (normalized.Length > maxLength)
        {
            throw new FileScanInvalidObjectKeyException(
                storeName,
                normalized,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ObjectKey exceeds maximum length of {maxLength} characters."));
        }

        if (normalized.StartsWith('/')
            || normalized.Contains('\\', StringComparison.Ordinal))
        {
            throw new FileScanInvalidObjectKeyException(
                storeName,
                normalized,
                "ObjectKey must be a relative forward-slash key without leading '/' or backslashes.");
        }

        if (normalized.Any(char.IsControl))
        {
            throw new FileScanInvalidObjectKeyException(
                storeName,
                normalized,
                "ObjectKey cannot contain control characters.");
        }

        var segments = normalized.Split('/');
        if (segments.Any(static segment =>
                segment.Length == 0
                || string.Equals(segment, ".", StringComparison.Ordinal)
                || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new FileScanInvalidObjectKeyException(
                storeName,
                normalized,
                "ObjectKey cannot contain empty or relative traversal segments ('.' or '..').");
        }

        return normalized;
    }
}
