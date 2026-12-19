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

        string partPath = destPath + ".part";
        Exception? lastError = null;

        foreach (string url in urls)
        {
            try
            {
                if (item.SourceRange is { } range)
                {
                    // A partial response must never be mistaken for the whole container
                    // or overwrite a working file before its own checksum has passed.
                    using var slice = new HttpRequestMessage(HttpMethod.Get, url);
                    long end = checked(range.Offset + item.Size - 1);
                    slice.Headers.Range = new RangeHeaderValue(range.Offset, end);
                    using var result = await _httpClient.SendAsync(slice, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    var received = result.Content.Headers.ContentRange;
                    if (result.StatusCode != HttpStatusCode.PartialContent ||
                        received?.From != range.Offset || received.To != end || received.Length != range.ContainerSize ||
                        (result.Content.Headers.ContentLength is long length && length != item.Size))
                        throw new InvalidDataException($"Invalid CDN range for {item.RelativePath}: {result.StatusCode} {received}");

                    string temp = destPath + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        await StreamToFileAsync(result, temp, false, onBytesRead, cancellationToken).ConfigureAwait(false);
                        if (!await IsFileValidAsync(temp, item.Size, item.Md5, cancellationToken).ConfigureAwait(false))
                            throw new InvalidDataException($"Invalid package entry: {item.RelativePath}");
                        cancellationToken.ThrowIfCancellationRequested();
                        File.Move(temp, destPath, overwrite: true);
                        return;
                    }
                    finally
                    {
                        File.Delete(temp);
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

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingLength > 0)
                {
                    File.Delete(partPath);
                    existingLength = 0;
                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                    using var retryResp = await _httpClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    retryResp.EnsureSuccessStatusCode();
                    await StreamToFileAsync(retryResp, partPath, append: false, onBytesRead, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    bool append = existingLength > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                    if (append)
                    {
                        onBytesRead(existingLength);
                    }
                    await StreamToFileAsync(response, partPath, append, onBytesRead, cancellationToken).ConfigureAwait(false);
                }

                File.Move(partPath, destPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "Download failed from {Url}, trying fallback if available.", url);
            }
        }

        throw lastError ?? new HttpRequestException($"Failed to download {item.RelativePath}");
    }

    private static async Task StreamToFileAsync(
        HttpResponseMessage response,
        string partPath,
        bool append,
        Action<long> onBytesRead,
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
            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            onBytesRead(read);
        }
    }
}
