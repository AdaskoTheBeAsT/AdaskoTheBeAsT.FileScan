using System;
using System.Collections.Generic;
using System.Text;

namespace AdaskoTheBeAsT.FileScan.WebApi.Security;

public static class LogEntrySanitizer
{
    public const int DefaultMaxLength = 256;

    private static readonly HashSet<string> SensitiveHeaderNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        "X-Api-Key",
        "ClientSecret",
    ];

    public static string Sanitize(
        string? input,
        int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var effectiveMax = maxLength > 0 ? maxLength : DefaultMaxLength;
        var sb = new StringBuilder(Math.Min(input.Length, effectiveMax));

        foreach (var ch in input)
        {
            if (sb.Length >= effectiveMax)
            {
                break;
            }

            if (IsDisallowedLogCharacter(ch))
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    public static bool IsSensitiveHeader(string? headerName) =>
        !string.IsNullOrWhiteSpace(headerName)
        && SensitiveHeaderNames.Contains(headerName.Trim());

    public static string RedactHeaderValue(
        string? headerName,
        string? value) =>
        IsSensitiveHeader(headerName)
            ? "[REDACTED]"
            : Sanitize(value);

    private static bool IsDisallowedLogCharacter(char ch) =>
        char.IsControl(ch)
        || ch is '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\uFEFF'
        || (ch >= '\u202A' && ch <= '\u202E')
        || (ch >= '\u2066' && ch <= '\u2069');
}
