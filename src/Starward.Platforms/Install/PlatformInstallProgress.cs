namespace Starward.Platforms.Install;

public enum PlatformInstallPhase
{
    Preparing = 0,
    Verifying = 1,
    Downloading = 2,
    Extracting = 3,
    Completed = 4,
    Paused = 5,
    Canceled = 6,
    Failed = 7,
}

public sealed record PlatformInstallProgress(
    PlatformInstallPhase Phase,
    long CompletedBytes,
    long TotalBytes,
    int CompletedFiles,
    int TotalFiles,
    double BytesPerSecond,
    string StatusText,
    string? ErrorMessage = null)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp(CompletedBytes * 100.0 / TotalBytes, 0, 100)
        : (TotalFiles > 0 ? Math.Clamp(CompletedFiles * 100.0 / TotalFiles, 0, 100) : 0);
}
