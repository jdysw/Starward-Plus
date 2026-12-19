using Starward.Core;
using Starward.Platforms.Gacha;

namespace Starward.Platforms.GameRecord;

public sealed record PlatformGameRecordStat(
    string Label,
    string Value,
    string? SubText = null);

public sealed record PlatformGameRecordCharacter(
    string Id,
    string Name,
    int Rarity,
    int Level,
    string? SubInfo = null,
    string? Profession = null,
    string? Element = null,
    string? AvatarUrl = null,
    string? WeaponInfo = null);

public sealed record PlatformGameRecordSection(
    string Title,
    List<PlatformGameRecordStat> Items);

public sealed record PlatformQuickLink(
    string Title,
    string Url,
    string? Description = null);

public sealed class PlatformGameRecordOverview
{
    public GameBiz GameBiz { get; init; }
    public string PublisherKey { get; init; } = string.Empty;
    public string RoleId { get; init; } = string.Empty;
    public string RoleName { get; init; } = string.Empty;
    public string ServerId { get; init; } = string.Empty;
    public string ServerName { get; init; } = string.Empty;
    public int Level { get; init; }
    public string? AvatarUrl { get; init; }
    public string? MainProgress { get; init; }

    public List<PlatformGameRecordStat> SummaryStats { get; init; } = [];
    public List<PlatformGameRecordCharacter> Characters { get; init; } = [];
    public List<PlatformGameRecordSection> ExtraSections { get; init; } = [];
    public List<PlatformQuickLink> QuickLinks { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;
}

public interface IPlatformGameRecordProvider
{
    bool Supports(GameBiz gameBiz);

    PlatformAccountDescriptor GetLoginAccount(GameBiz gameBiz);

    Task<PlatformGameRecordOverview> GetOverviewAsync(
        GameBiz gameBiz,
        string tokenPayload,
        CancellationToken cancellationToken = default);
}
