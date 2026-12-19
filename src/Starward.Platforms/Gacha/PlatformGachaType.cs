using Starward.Core.Gacha;

namespace Starward.Platforms.Gacha;

public sealed record PlatformGachaType(
    int Value,
    string LocalizedName,
    int SoftPity = 66,
    int HardPity = 80) : IGachaType
{
    public string ToLocalization() => LocalizedName;
}
