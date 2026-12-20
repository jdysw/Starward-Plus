using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace Starward.Platforms.Install;

public sealed partial class PlatformInstallRunner
{
    private async Task DownloadWithFailoverAsync(
        PlatformDownloadItem item,
        string destPath,
        Action<long> onBytesRead,
        Action<long> onRollbackBytes,
        AsyncBandwidthLimiter bandwidthLimiter,
        CancellationToken cancellationToken)
    {
        var urls = new List<string> { item.PrimaryUrl };
        foreach (var b in item.BackupUrls)
        {
            if (!string.IsNullOrWhiteSpace(b) && !urls.Contains(b, StringComparer.OrdinalIgnoreCase))
            {
                urls.Add(b);
            }
        }

        const int maxRounds = 4;
        string partPath = destPath + ".part";
        Exception? lastError = null;
        bool countedInitialPartBytes = false;

        for (int round = 0; round < maxRounds; round++)
        {
            if (round > 0)
            {
                int backoffMs = Math.Min(1000 * (1 << (round - 1)), 6000);
                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
            }

            foreach (string url in urls)
            {
                long sliceAttemptBytes = 0;
                try
                {
                    if (item.SourceRange is { } range)
                    {
                        // A partial response must never be mistaken for the whole container
                        // or overwrite a working file before its own checksum has passed.
                        using var slice = new HttpRequestMessage(HttpMethod.Get, url);
                        long end = checked(range.Offset + item.Size - 1);
                        slice.Headers.Range = new RangeHeaderValue(range.Offset, end);
                        using var result = await _downloadClient.SendAsync(slice, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        var received = result.Content.Headers.ContentRange;
                        if (result.StatusCode != HttpStatusCode.PartialContent ||
                            received?.From != range.Offset || received.To != end || received.Length != range.ContainerSize ||
                            (result.Content.Headers.ContentLength is long length && length != item.Size))
                            throw new InvalidDataException($"Invalid CDN range for {item.RelativePath}: {result.StatusCode} {received}");

                        string temp = destPath + "." + Guid.NewGuid().ToString("N") + ".part";
                        try
                        {
                            await StreamToFileAsync(result, temp, false, b =>
                            {
                                sliceAttemptBytes += b;
                                onBytesRead(b);
                            }, bandwidthLimiter, cancellationToken).ConfigureAwait(false);
                            if (!await IsFileValidAsync(temp, item.Size, item.Md5, cancellationToken).ConfigureAwait(false))
                                throw new InvalidDataException($"Invalid package entry: {item.RelativePath}");
                            cancellationToken.ThrowIfCancellationRequested();
                            File.Move(temp, destPath, overwrite: true);
                            return;
                        }
                        finally
                        {
                            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        }
                    }

                    long existingLength = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                    if (item.Size > 0 && existingLength > item.Size)
                    {
                        File.Delete(partPath);
                        existingLength = 0;
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (existingLength > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(existingLength, null);
                    }

                    using var response = await _downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingLength > 0)
                    {
                        File.Delete(partPath);
                        existingLength = 0;
                        using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                        using var retryResp = await _downloadClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        retryResp.EnsureSuccessStatusCode();
                        await StreamToFileAsync(retryResp, partPath, append: false, onBytesRead, bandwidthLimiter, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        response.EnsureSuccessStatusCode();
                        bool append = existingLength > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                        if (append && !countedInitialPartBytes)
                        {
                            countedInitialPartBytes = true;
                            onBytesRead(existingLength);
                        }
                        await StreamToFileAsync(response, partPath, append, onBytesRead, bandwidthLimiter, cancellationToken).ConfigureAwait(false);
                    }

                    File.Move(partPath, destPath, overwrite: true);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (sliceAttemptBytes > 0)
                    {
                        onRollbackBytes(sliceAttemptBytes);
                    }
                    lastError = ex;
                    _logger.LogWarning(ex, "Download failed from {Url} (round {Round}/{MaxRounds}), retrying or trying fallback.", url, round + 1, maxRounds);
                }
            }
        }

        throw lastError ?? new HttpRequestException($"Failed to download {item.RelativePath}");
    }

    private static async Task StreamToFileAsync(
        HttpResponseMessage response,
        string partPath,
        bool append,
        Action<long> onBytesRead,
        AsyncBandwidthLimiter bandwidthLimiter,
        CancellationToken cancellationToken)
    {
        await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var fileStream = new FileStream(
            partPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true);

        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await bandwidthLimiter.ThrottleAsync(read, cancellationToken).ConfigureAwait(false);
            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            onBytesRead(read);
        }
    }

    private sealed class AsyncBandwidthLimiter : IDisposable
    {
        private readonly Func<long>? _getLimitBytesPerSec;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long _windowStartTicks = Stopwatch.GetTimestamp();
        private long _bytesInWindow;

        public AsyncBandwidthLimiter(Func<long>? getLimitBytesPerSec)
        {
            _getLimitBytesPerSec = getLimitBytesPerSec;
        }

        public void Dispose() => _gate.Dispose();

        public async Task ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            long limit = _getLimitBytesPerSec?.Invoke() ?? 0;
            if (limit <= 0 || bytes <= 0)
            {
                return;
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                long now = Stopwatch.GetTimestamp();
                double elapsedSec = (now - _windowStartTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 1.0)
                {
                    _windowStartTicks = now;
                    _bytesInWindow = 0;
                    elapsedSec = 0;
                }

                _bytesInWindow += bytes;
                if (_bytesInWindow > limit)
                {
                    double expectedSec = _bytesInWindow / (double)limit;
                    int delayMs = (int)Math.Ceiling((expectedSec - elapsedSec) * 1000.0);
                    if (delayMs > 0)
                    {
                        await Task.Delay(Math.Min(delayMs, 2000), cancellationToken).ConfigureAwait(false);
                    }
                    _windowStartTicks = Stopwatch.GetTimestamp();
                    _bytesInWindow = 0;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
