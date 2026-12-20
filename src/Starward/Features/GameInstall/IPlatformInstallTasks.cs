using Starward.Core.HoYoPlay;
using Starward.GameInstall;
using System.Threading.Tasks;

namespace Starward.Features.GameInstall;

/// <summary>
/// Routes supported games independently of the native installer RPC.
/// A supported game can have no current task, so routing must precede lookup.
/// </summary>
internal interface IPlatformInstallTasks
{
    bool IsThirdPartyGame(GameId gameId);
    GameInstallProgress? GetTask(GameId gameId);
    Task<GameInstallProgress?> StartOrContinueAsync(GameInstallOperation operation, GameId gameId, string installPath, LauncherConfig launcher);
    GameInstallProgress PauseTask(GameInstallProgress task);
    GameInstallProgress StopTask(GameInstallProgress task);
}
