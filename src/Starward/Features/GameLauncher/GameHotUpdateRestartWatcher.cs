using Starward.Core.HoYoPlay;
using Starward.Platforms;
using System;
using System.Collections.Generic;
using System.IO;

namespace Starward.Features.GameLauncher;

/// <summary>
/// Captures a lightweight pre-launch metadata snapshot of game hot-update patch/version files
/// so Starward can distinguish a clean in-game hot-update exit from a normal user quit or crash.
/// </summary>
internal sealed class GameHotUpdateSnapshot
{
    private const int MaxTrackedFilesPerRoot = 4096;

    private static readonly HashSet<string> PatchExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak",
        ".utoc",
        ".ucas",
        ".patch",
        ".sig",
        ".pck",
        ".blk",
        ".bundle",
        ".ab",
    };

    private static readonly HashSet<string> VersionFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "version.txt",
        "version.json",
        "patch_version.txt",
        "hotfix_version.txt",
        "res_revision",
        "data_revision",
        "silence_revision",
        "audio_revision",
        "kr_game_version",
        "asset_index",
        "pkg_version",
        "hotupdate.json",
        "hotfix.json",
    };

    private static readonly EnumerationOptions ShallowPatchEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        MaxRecursionDepth = 4,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly IReadOnlyList<string> _watchDirectories;
    private readonly Dictionary<string, FileStamp> _baseline;

    private GameHotUpdateSnapshot(IReadOnlyList<string> watchDirectories, Dictionary<string, FileStamp> baseline)
    {
        _watchDirectories = watchDirectories;
        _baseline = baseline;
    }

    public static GameHotUpdateSnapshot Capture(GameId gameId, string? installPath)
    {
        var dirs = ResolvePatchDirectories(gameId, installPath);
        var baseline = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in dirs)
        {
            ScanDirectory(dir, baseline);
        }
        return new GameHotUpdateSnapshot(dirs, baseline);
    }

    /// <summary>
    /// Returns true if a hot-update patch or version file was newly created or modified
    /// during the game session and within <paramref name="recencyWindow"/> before process exit.
    /// </summary>
    public bool TryDetectHotUpdateBeforeExit(
        DateTime sessionStartUtc,
        DateTime exitUtc,
        TimeSpan recencyWindow,
        out string? changedFilePath)
    {
        changedFilePath = null;
        if (_watchDirectories.Count == 0)
        {
            return false;
        }

        DateTime earliestAcceptableWrite = sessionStartUtc.AddSeconds(-2);
        DateTime latestRecencyFloor = exitUtc - recencyWindow;
        if (latestRecencyFloor < earliestAcceptableWrite)
        {
            latestRecencyFloor = earliestAcceptableWrite;
        }

        var current = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in _watchDirectories)
        {
            ScanDirectory(dir, current);
        }

        DateTime newestMatchUtc = DateTime.MinValue;
        foreach (var (path, stamp) in current)
        {
            if (stamp.LastWriteUtc < latestRecencyFloor)
            {
                continue;
            }
            bool isNewOrChanged = !_baseline.TryGetValue(path, out var before)
                || before.Length != stamp.Length
                || before.LastWriteUtc != stamp.LastWriteUtc;
            if (isNewOrChanged && stamp.LastWriteUtc > newestMatchUtc)
            {
                newestMatchUtc = stamp.LastWriteUtc;
                changedFilePath = path;
            }
        }

        return changedFilePath is not null;
    }

    /// <summary>
    /// Only treat clean exit code 0 (or inaccessible elevated exit code when paired with fresh patch writes)
    /// as eligible for launcher-assisted hot-update relaunch. Never relaunch on crashes or Task Manager kills (exit code 1).
    /// </summary>
    public static bool IsEligibleForHotUpdateRelaunch(int? exitCode)
    {
        return exitCode is null or 0;
    }

    private static List<string> ResolvePatchDirectories(GameId gameId, string? installPath)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                string full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    result.Add(full);
                }
            }
            catch { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (gameId == PlatformIds.SilverPalaceCN)
        {
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                AddCandidate(Path.Combine(installPath, "SilverPalace", "Content", "Paks"));
                AddCandidate(Path.Combine(installPath, "SilverPalace", "Saved", "PersistentDownloadDir"));
                AddCandidate(Path.Combine(installPath, "SilverPalace", "Saved", "Paks"));
                AddCandidate(Path.Combine(installPath, "SilverPalace", "Saved", "Patch"));
                AddCandidate(Path.Combine(installPath, "Silver Palace", "SilverPalace", "Content", "Paks"));
                AddCandidate(Path.Combine(installPath, "Silver Palace", "SilverPalace", "Saved", "PersistentDownloadDir"));
            }
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                AddCandidate(Path.Combine(localAppData, "SilverPalace", "Saved", "PersistentDownloadDir"));
                AddCandidate(Path.Combine(localAppData, "SilverPalace", "Saved", "Paks"));
            }
            return result;
        }

        if (gameId == PlatformIds.WuwaCN || gameId == PlatformIds.WuwaGlobal)
        {
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                AddCandidate(Path.Combine(installPath, "Client", "Content", "Paks"));
                AddCandidate(Path.Combine(installPath, "Client", "Saved", "PersistentDownloadDir"));
                AddCandidate(Path.Combine(installPath, "Client", "Saved", "Paks"));
                AddCandidate(Path.Combine(installPath, "Client", "Saved", "Patch"));
            }
            return result;
        }

        if (gameId == PlatformIds.NevernessCN)
        {
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                AddCandidate(Path.Combine(installPath, "HTGame", "Content", "Paks"));
                AddCandidate(Path.Combine(installPath, "HTGame", "Saved", "PersistentDownloadDir"));
                AddCandidate(Path.Combine(installPath, "Client", "WindowsNoEditor", "HT", "Content", "Paks"));
                AddCandidate(Path.Combine(installPath, "Client", "WindowsNoEditor", "HT", "Saved", "PersistentDownloadDir"));
            }
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                AddCandidate(Path.Combine(localAppData, "HT", "Saved", "PersistentDownloadDir"));
            }
            return result;
        }

        if (!string.IsNullOrWhiteSpace(installPath) && Directory.Exists(installPath))
        {
            // Unity / HoYo / Hypergryph / Manjuu *_Data\Persistent directories
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(installPath, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    AddCandidate(Path.Combine(subDir, "Persistent"));
                }
            }
            catch { }

            // Generic Unreal Engine layout fallback
            AddCandidate(Path.Combine(installPath, "Content", "Paks"));
            AddCandidate(Path.Combine(installPath, "Saved", "PersistentDownloadDir"));
        }

        return result;
    }

    private static void ScanDirectory(string directory, Dictionary<string, FileStamp> target)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        int count = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", ShallowPatchEnumOptions))
            {
                if (++count > MaxTrackedFilesPerRoot)
                {
                    break;
                }

                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(fileName);
                if (!PatchExtensions.Contains(ext) && !VersionFileNames.Contains(fileName))
                {
                    continue;
                }

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists)
                    {
                        target[file] = new FileStamp(fi.Length, fi.LastWriteTimeUtc);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);
}
