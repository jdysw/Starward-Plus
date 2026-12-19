using Starward.Core.HoYoPlay;
using System.Diagnostics;

namespace Starward.Features.GameLauncher;

public sealed class GameProcessRestartedMessage
{
    public GameId GameId { get; }

    public Process Process { get; }

    public GameProcessRestartedMessage(GameId gameId, Process process)
    {
        GameId = gameId;
        Process = process;
    }
}
