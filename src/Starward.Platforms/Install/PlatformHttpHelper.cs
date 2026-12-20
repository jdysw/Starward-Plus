using System.Net;
using System.Net.Http.Json;

namespace Starward.Platforms.Install;

/// <summary>
/// Shared transient-fault resilience helpers for third-party platform API &amp; manifest requests
/// (Kuro, Hypergryph, Neverness, SilverPalace, Manjuu).
/// Retries transient SSL/TLS handshake resets, HTTP/2-HTTP/3 stream errors, and network timeouts
/// with exponential backoff, falling back to HTTP/1.1 after the first failure.
/// </summary>
internal static class PlatformHttpHelper
{
    public static async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient httpClient,
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken,
        int maxAttempts = 3,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        Exception? lastError = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                int delayMs = Math.Min(500 * (1 << (attempt - 1)), 3000);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }

            using var request = requestFactory();
            if (attempt > 0)
            {
                // Downgrade to HTTP/1.1 on retry to sidestep flaky CDN HTTP/2 or HTTP/3 QUIC TLS multiplexing
                request.Version = HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            try
            {
                var response = await httpClient.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout || response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (attempt + 1 < maxAttempts)
                    {
                        response.Dispose();
                        continue;
                    }
                }
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt + 1 < maxAttempts && IsTransientNetworkException(ex))
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException("HTTP request failed after retries.");
    }

    public static async Task<byte[]> GetByteArrayWithRetryAsync(
        HttpClient httpClient,
        string url,
        CancellationToken cancellationToken,
        int maxAttempts = 3)
    {
        using var resp = await SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Get, url),
            cancellationToken,
            maxAttempts).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> GetStringWithRetryAsync(
        HttpClient httpClient,
        string url,
        CancellationToken cancellationToken,
        int maxAttempts = 3)
    {
        using var resp = await SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Get, url),
            cancellationToken,
            maxAttempts).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public static Task<HttpResponseMessage> PostAsJsonWithRetryAsync<T>(
        HttpClient httpClient,
        string url,
        T payload,
        CancellationToken cancellationToken,
        int maxAttempts = 3)
    {
        return SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) },
            cancellationToken,
            maxAttempts);
    }

    private static bool IsTransientNetworkException(Exception ex)
    {
        return ex is HttpRequestException
            or IOException
            or TaskCanceledException
            or TimeoutException;
    }
}
