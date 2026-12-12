using System.Net.Http;

namespace AdaskoTheBeAsT.FileScan.Client.Http;

internal static class FileScanHttpRequestOptions
{
    public static readonly HttpRequestOptionsKey<bool> AllowRetryKey = new("FileScan.AllowRetry");

    public static bool CanSafelyRetry(
        HttpRequestMessage? request,
        long maxRetryableContentBytes)
    {
        if (request is null)
        {
            return false;
        }

        if (request.Options.TryGetValue(AllowRetryKey, out var allowRetry)
            && !allowRetry)
        {
            return false;
        }

        if (request.Content is null)
        {
            return true;
        }

        var contentLength = request.Content.Headers.ContentLength;
        return contentLength.HasValue
               && contentLength.Value <= maxRetryableContentBytes
               && request.Content is not NonDisposingStreamContent;
    }
}
