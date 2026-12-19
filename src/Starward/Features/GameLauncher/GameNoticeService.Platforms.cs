using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.GameInstall;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

internal partial class GameNoticeService
{
    public async Task<GameContent?> GetThirdPartyGameContentAsync(GameId gameId, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var hoYoPlayService = AppConfig.GetService<HoYoPlayService>();
        if (!forceRefresh)
        {
            var cached = hoYoPlayService.GetCachedGameContent(gameId);
            if (cached is not null && (cached.Posts?.Count > 0 || cached.Banners?.Count > 0))
            {
                return cached;
            }
        }
        return await hoYoPlayService.GetGameContentAsync(gameId, cancellationToken);
    }


    public void MarkThirdPartyNoticeRead(GameBiz gameBiz, GameContent? content)
    {
        PlatformGameNoticeHelper.MarkNoticeRead(gameBiz, content, _logger);
    }
}
