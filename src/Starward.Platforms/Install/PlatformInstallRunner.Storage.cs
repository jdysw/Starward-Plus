namespace Starward.Platforms.Install;

public sealed partial class PlatformInstallRunner
{
    public static DiskSpaceCheckResult CheckDiskSpace(string installDirectory, PlatformInstallPlan plan)
    {
        long total = Math.Max(0, plan.TotalBytes);
        if (plan.Mode == PlatformInstallMode.FileManifest && !plan.IsPredownload && Directory.Exists(installDirectory))
        {
            long deltaBytes = 0;
            foreach (var item in plan.Items)
            {
                long expectedSize = item.IsBinaryDiff && item.TargetSize > 0 ? item.TargetSize : item.Size;
                string fullPath = Path.Combine(installDirectory, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath) || new FileInfo(fullPath).Length != expectedSize)
                {
                    deltaBytes += Math.Max(0, item.Size);
                }
            }
            total = deltaBytes;
        }
        double multiplier = (plan.Mode == PlatformInstallMode.ArchiveParts && !plan.IsPredownload) ? 2.1 : 1.1;
        long required = (long)(total * multiplier);
        try
        {
            string full = Path.GetFullPath(installDirectory);
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    return new DiskSpaceCheckResult(drive.AvailableFreeSpace >= required, required, drive.AvailableFreeSpace, root);
                }
            }
        }
        catch { }
        return new DiskSpaceCheckResult(true, required, -1, string.Empty);
    }

    public static IReadOnlyList<ObsoleteFileEntry> FindObsoleteFiles(
        string installDirectory,
        PlatformInstallPlan latestPlan,
        IReadOnlyDictionary<string, (long Size, string? Md5)>? baselineManifest = null,
        IReadOnlyList<string>? protectedPrefixes = null)
    {
        var results = new List<ObsoleteFileEntry>();
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
        {
            return results;
        }

        var activeSet = new HashSet<string>(
            latestPlan.Items.Select(x => x.RelativePath.Replace('\\', '/').TrimStart('/')),
            StringComparer.OrdinalIgnoreCase);

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (latestPlan.DeleteFiles is not null)
        {
            foreach (string rel in latestPlan.DeleteFiles)
            {
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    candidates.Add(rel.Replace('\\', '/').TrimStart('/'));
                }
            }
        }
        if (ReadManifestCache(installDirectory) is { } cached)
        {
            foreach (string key in cached.Keys)
            {
                candidates.Add(key.Replace('\\', '/').TrimStart('/'));
            }
        }
        if (baselineManifest is not null)
        {
            foreach (string key in baselineManifest.Keys)
            {
                candidates.Add(key.Replace('\\', '/').TrimStart('/'));
            }
        }

        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)) + Path.DirectorySeparatorChar;
        foreach (string rel in candidates)
        {
            if (activeSet.Contains(rel) || IsProtectedRelativePath(rel, protectedPrefixes))
            {
                continue;
            }
            try
            {
                string full = Path.GetFullPath(Path.Combine(installDirectory, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    results.Add(new ObsoleteFileEntry(rel, full, new FileInfo(full).Length));
                }
            }
            catch { }
        }
        return results;
    }

    public static (int DeletedCount, long FreedBytes) DeleteObsoleteFiles(
        string installDirectory,
        IEnumerable<string> relativePaths,
        IReadOnlyList<string>? protectedPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
        {
            return (0, 0);
        }
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)) + Path.DirectorySeparatorChar;
        int deleted = 0;
        long freed = 0;
        foreach (string rel in relativePaths)
        {
            string normalized = rel.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(normalized) || IsProtectedRelativePath(normalized, protectedPrefixes))
            {
                continue;
            }
            try
            {
                string full = Path.GetFullPath(Path.Combine(installDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    continue;
                }
                long len = new FileInfo(full).Length;
                File.Delete(full);
                deleted++;
                freed += len;
            }
            catch { }
        }
        return (deleted, freed);
    }

    private static bool IsProtectedRelativePath(string normalizedRel, IReadOnlyList<string>? protectedPrefixes)
    {
        if (protectedPrefixes is null || protectedPrefixes.Count == 0)
        {
            return false;
        }
        foreach (string prefix in protectedPrefixes)
        {
            string p = prefix.Replace('\\', '/').TrimStart('/');
            if (!p.EndsWith('/')) p += "/";
            if (normalizedRel.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
