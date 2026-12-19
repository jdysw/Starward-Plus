namespace Starward.Platforms.Install;

public sealed partial class PlatformInstallRunner
{
    // The persisted marker is informational. It must never choose a move or cleanup target.
    private static string GetPredownloadPath(string installDirectory, PlatformInstallPlan plan)
    {
        var root = Path.GetFullPath(installDirectory);
        if (plan.Mode == PlatformInstallMode.ArchiveParts)
            return Child(root, "Diffs");

        var version = plan.TargetVersion;
        if (string.IsNullOrWhiteSpace(version) || version.TrimEnd(' ', '.').Length == 0
            || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || version.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidDataException("Invalid predownload version directory.");

        return Child(Child(root, ".starward_predownload"), version);

        static string Child(string parent, string name)
        {
            var path = Path.Combine(parent, name);
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked predownload directories are not supported.");
            return path;
        }
    }
}
