namespace Starward.Platforms.Custom;

/// <summary>
/// Persisted definition for a user-added custom local PC game.
/// </summary>
public sealed class CustomGameRecord
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string ExePath { get; set; } = "";

    public string? LaunchArguments { get; set; }

    public string? WorkingDirectory { get; set; }

    public string? IconPath { get; set; }

    public string? BackgroundPath { get; set; }

    public string? ScreenshotDirectory { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string InstallDirectory => !string.IsNullOrWhiteSpace(WorkingDirectory)
        ? WorkingDirectory
        : Path.GetDirectoryName(ExePath) ?? "";

    public string ExeFileName => Path.GetFileName(ExePath);
}
