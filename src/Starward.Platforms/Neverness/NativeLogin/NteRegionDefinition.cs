using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Nte.Login;

// Public installation identity shared by the native plugin and LoginHost.
// SDK image/layout profiles are kept separately from these stable identities.
internal sealed class NteRegionDefinition
{
    internal const string CnAppId = "1289", GlobalAppId = "3000001", TaiwanAppId = "2000013";
    internal const string BilibiliProfileName = "NteBilibili";
    internal const string CnLauncherDirectory = "NTELauncher", GlobalLauncherDirectory = "NTEGlobal", TaiwanLauncherDirectory = "NTETW";
    internal const string BilibiliLauncherDirectory = "NTELauncherBilibili", MainlandLauncherDirectory = "NTELauncherMainland";
    internal const string ManagedGlobalLauncherDirectory = "NTELauncherGlobal", ManagedTaiwanLauncherDirectory = "NTELauncherTaiwan";
    private const string LegacyBilibiliLauncherDirectory = "NTELauncherBili", LegacyCnLauncherDirectory = "NTELauncherCN";
    internal const string LauncherConfigPath = "Config/Config.ini";
    internal const string BilibiliLauncherVersionPath = "/hd/publish_ob_B/launcher/Version.ini";
    internal const string RequiredGameArguments = "/Game/LoginAndCreate/Map/Updater/Updater_P -SAVEWINPOS=1";
    internal const string PatcherSdkRelativePath = "UserData/Patcher/PatcherSDK";
    internal static string GameExecutableRelativePath { get; } =
        Path.Combine("Client", "WindowsNoEditor", "HT", "Binaries", "Win64", "HTGame.exe");
    internal static NteRegionDefinition CN { get; } = new(NteHostRegion.CN, CnAppId, CnLauncherDirectory, "NTEGame.exe", 1);
    internal static NteRegionDefinition Bilibili { get; } =
        new(NteHostRegion.Bilibili, CnAppId, CnLauncherDirectory, CN.LauncherExecutable, CN.LoginNotification);
    internal static NteRegionDefinition Global { get; } = new(NteHostRegion.Global, GlobalAppId, GlobalLauncherDirectory, "NTEGlobalGame.exe", 100);
    internal static NteRegionDefinition Taiwan { get; } = new(NteHostRegion.Taiwan, TaiwanAppId, TaiwanLauncherDirectory, "NTETWGame.exe", 100);

    internal NteHostRegion Region { get; }
    internal string AppId { get; }
    internal int ApplicationId => int.Parse(AppId, CultureInfo.InvariantCulture);
    internal string LauncherDirectory { get; }
    internal string LauncherExecutable { get; }
    internal uint LoginNotification { get; }
    internal bool IsOverseas => Region is NteHostRegion.Global or NteHostRegion.Taiwan;
    internal static readonly string[] MainlandLauncherDirectories =
        [CnLauncherDirectory, BilibiliLauncherDirectory, MainlandLauncherDirectory, LegacyBilibiliLauncherDirectory, LegacyCnLauncherDirectory];

    internal string LauncherDirectoryFor(string root)
    {
        bool Installed(string directory) => File.Exists(Path.Combine(root, directory, LauncherExecutable));
        if (Installed(LauncherDirectory) && (IsOverseas || IsStockBilibili(root) == (Region == NteHostRegion.Bilibili)))
            return LauncherDirectory;
        return Region switch
        {
            NteHostRegion.CN when Installed(LegacyCnLauncherDirectory) => LegacyCnLauncherDirectory,
            NteHostRegion.Bilibili when Installed(LegacyBilibiliLauncherDirectory) => LegacyBilibiliLauncherDirectory,
            NteHostRegion.CN => MainlandLauncherDirectory,
            NteHostRegion.Bilibili => BilibiliLauncherDirectory,
            NteHostRegion.Global => ManagedGlobalLauncherDirectory,
            NteHostRegion.Taiwan => ManagedTaiwanLauncherDirectory,
            _ => throw new ArgumentException("Unknown NTE region.", nameof(Region))
        };
    }

    internal static bool IsStockBilibili(string root)
    {
        string config = Path.Combine(root, CnLauncherDirectory, LauncherConfigPath);
        return File.Exists(config) ? IsBilibiliConfiguration(config) :
            File.Exists(Path.Combine(root, ".collapse_nte_config")) &&
            File.ReadLines(Path.Combine(root, ".collapse_nte_config")).Contains("Region=Bilibili", StringComparer.Ordinal);
    }

    internal static bool IsBilibiliConfiguration(string config)
    {
        if (!File.Exists(config)) return false;
        foreach (string line in File.ReadLines(config))
        {
            int separator = line.IndexOf('=');
            if (separator < 0) continue;
            string key = line[..separator].Trim();
            if (!key.Equals("VersionInfoFileURL", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("BackupVersionURL", StringComparison.OrdinalIgnoreCase)) continue;
            if (Uri.TryCreate(line[(separator + 1)..].Trim().Trim('"'), UriKind.Absolute, out Uri? url) &&
                url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
                url.Host is "yhcdn1.wmupd.com" or "yhcdn2.wmupd.com" &&
                url.AbsolutePath == BilibiliLauncherVersionPath) return true;
        }
        return false;
    }

    private NteRegionDefinition(NteHostRegion region, string appId, string launcher, string executable, uint notification)
    { Region = region; AppId = appId; LauncherDirectory = launcher; LauncherExecutable = executable; LoginNotification = notification; }

    internal static NteRegionDefinition From(NteHostRegion region) => region switch
    {
        NteHostRegion.CN => CN, NteHostRegion.Bilibili => Bilibili,
        NteHostRegion.Global => Global, NteHostRegion.Taiwan => Taiwan,
        _ => throw new ArgumentException("Unknown NTE region.", nameof(region))
    };
    internal static NteRegionDefinition FromLauncherDirectory(string directory) => directory switch
    {
        CnLauncherDirectory or MainlandLauncherDirectory or LegacyCnLauncherDirectory => CN,
        BilibiliLauncherDirectory or LegacyBilibiliLauncherDirectory => Bilibili,
        GlobalLauncherDirectory or ManagedGlobalLauncherDirectory => Global,
        TaiwanLauncherDirectory or ManagedTaiwanLauncherDirectory => Taiwan,
        _ => throw new ArgumentException("Unknown NTE launcher directory.", nameof(directory))
    };
    internal static string? ReadResourceProfile(string? root, string launcher, string appId)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        string ini = Path.Combine(root, launcher, "UserData", "Config", "Config.ini");
        if (File.Exists(ini))
        {
            bool section = false;
            foreach (string raw in File.ReadLines(ini))
            {
                string line = raw.Trim();
                if (line.StartsWith('[')) section = line.Equals("[MulClient]", StringComparison.OrdinalIgnoreCase);
                int split = line.IndexOf('=');
                if (section && split > 0 && line[..split].Trim().Equals("Category", StringComparison.OrdinalIgnoreCase)
                    && line[(split + 1)..].Trim() is { Length: > 0 } id)
                    return id;
            }
        }
        string marker = Path.Combine(root, ".collapse_nte_config");
        if (!File.Exists(marker)) return null;
        string[] lines = File.ReadAllLines(marker);
        if (lines.Any(l => l.StartsWith("AppId=") && l != "AppId=" + appId)) return null;
        return lines.FirstOrDefault(l => l.StartsWith("ResourceProfile=", StringComparison.Ordinal))?["ResourceProfile=".Length..].Trim();
    }

    internal static bool ValidResourceProfile(string id) =>
        id.Length is > 0 and <= 128 && !id.EndsWith('.') &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal string ProfileLauncherDirectory(string root)
    {
        string active = LauncherDirectoryFor(root);
        return !Directory.Exists(Path.Combine(root, active)) && !File.Exists(Path.Combine(root, LauncherDirectory, LauncherExecutable)) &&
            Directory.Exists(Path.Combine(root, LauncherDirectory))
            ? LauncherDirectory : active;
    }

    internal string InstalledSdkPath(string root, string? directory = null)
    {
        directory ??= ProfileLauncherDirectory(root);
        string launcher = Path.Combine(root, directory);
        string? id = ReadResourceProfile(root, directory, AppId);
        if (id != null && ValidResourceProfile(id))
        {
            string scoped = Path.Combine(launcher, "UserData", "Patcher", id, "PatcherSDK");
            if (File.Exists(Path.Combine(scoped, "config.xml")) && File.Exists(Path.Combine(scoped, "ResList.xml")))
                return scoped;
        }
        return Path.Combine(launcher, "UserData", "Patcher", "PatcherSDK");
    }

    internal static bool IsSupportedAppId(string appId) => appId is CnAppId or GlobalAppId or TaiwanAppId;
}
