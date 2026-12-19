using Starward.Core;
using Starward.Platforms.Gacha;

namespace Starward.Platforms.DailyNote;

/// <summary>
/// A single key/value metric displayed in a third-party game's daily note flyout.
/// </summary>
public sealed record PlatformDailyNoteMetric(
    string Label,
    string Value,
    string? SubText = null,
    bool IsHighlight = false);

/// <summary>
/// Unified real-time daily note snapshot for a third-party game (Arknights, Endfield, Wuthering Waves).
/// </summary>
public sealed class PlatformDailyNoteData
{
    public GameBiz GameBiz { get; init; }
    public string PublisherKey { get; init; } = string.Empty;
    public string RoleId { get; init; } = string.Empty;
    public string RoleName { get; init; } = string.Empty;
    public string ServerId { get; init; } = string.Empty;
    public string ServerName { get; init; } = string.Empty;
    public string LevelText { get; init; } = string.Empty;
    public string? AvatarUrl { get; init; }
    public string? ExtraUserId { get; init; }

    public string StaminaName { get; init; } = "体力";
    public int CurrentStamina { get; init; }
    public int MaxStamina { get; init; }
    public DateTimeOffset? FullRecoveryTime { get; init; }
    public string? StaminaSubText { get; init; }

    public bool SupportsCheckIn { get; init; }
    public bool? HasCheckedInToday { get; set; }
    public string? CheckInHint { get; set; }

    public List<PlatformDailyNoteMetric> Metrics { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;

    public static string FormatRecoveryText(int current, int max, DateTimeOffset? fullTime)
    {
        if (max > 0 && current >= max)
        {
            return "已回满";
        }
        if (fullTime is null)
        {
            return string.Empty;
        }
        DateTimeOffset local = fullTime.Value.ToLocalTime();
        TimeSpan remain = local - DateTimeOffset.Now;
        if (remain <= TimeSpan.Zero)
        {
            return "已回满";
        }
        string dayPrefix = local.Date == DateTimeOffset.Now.Date
            ? "今天"
            : local.Date == DateTimeOffset.Now.Date.AddDays(1)
                ? "明天"
                : local.ToString("MM/dd");
        int hours = (int)remain.TotalHours;
        int minutes = remain.Minutes;
        return $"预计 {dayPrefix} {local:HH:mm} 回满（剩余 {hours}小时{minutes}分）";
    }
}

/// <summary>
/// Result of executing a daily check-in action for a third-party game.
/// </summary>
public sealed record PlatformCheckInResult(
    bool Success,
    bool AlreadyCheckedIn,
    string Message);

/// <summary>
/// Provider interface for third-party game daily notes (stamina, dailies, weeklies) and daily check-in.
/// </summary>
public interface IPlatformDailyNoteProvider
{
    bool Supports(GameBiz gameBiz);

    PlatformAccountDescriptor GetLoginAccount(GameBiz gameBiz);

    Task<PlatformDailyNoteData> GetDailyNoteAsync(
        GameBiz gameBiz,
        string tokenPayload,
        CancellationToken cancellationToken = default);

    Task<PlatformCheckInResult> CheckInAsync(
        GameBiz gameBiz,
        string tokenPayload,
        PlatformDailyNoteData? cachedNote = null,
        CancellationToken cancellationToken = default);
}
