using System.Security.Cryptography;

namespace Starward.Platforms.Install;

public sealed partial class PlatformInstallRunner
{
    private static async Task<bool> IsFileValidAsync(string path, long expectedSize, string? expectedMd5, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        var fi = new FileInfo(path);
        if (expectedSize > 0 && fi.Length != expectedSize)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(expectedMd5))
        {
            string actual = await ComputeMd5Async(path, cancellationToken).ConfigureAwait(false);
            return string.Equals(actual, expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static async Task<string> ComputeMd5Async(string path, CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await MD5.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
