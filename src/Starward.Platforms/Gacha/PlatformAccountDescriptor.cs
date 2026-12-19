namespace Starward.Platforms.Gacha;

/// <summary>
/// Describes an official web account login flow that can mint credentials for direct gacha syncing
/// (e.g., Hypergryph CN / Gryphline Global official web user center).
/// </summary>
public sealed record PlatformAccountDescriptor(
    string PublisherKey,
    string DisplayName,
    string LoginUrl,
    string OfficialTokenProbeUrl,
    string? BilibiliTokenProbeUrl = null,
    string Host = "hypergryph.com",
    bool IsGlobal = false);
