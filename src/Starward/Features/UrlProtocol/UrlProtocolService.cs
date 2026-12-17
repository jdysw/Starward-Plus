using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameLauncher;
using Starward.Features.PlayTime;
using Starward.Platforms;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Web;
using Vanara.PInvoke;

namespace Starward.Features.UrlProtocol;

internal class UrlProtocolService
{



    public static void RegisterProtocol()
    {
        UnregisterProtocol();
        string exe;
        if (AppConfig.IsPortable)
        {
            if (AppConfig.IsScoopManaged || string.IsNullOrWhiteSpace(AppConfig.StarwardPortableLauncherExecutePath))
            {
                exe = AppConfig.StarwardExecutePath;
            }
            else
            {
                exe = AppConfig.StarwardPortableLauncherExecutePath;
            }
        }
        else
        {
            exe = AppConfig.StarwardExecutePath;
        }
        string command = $"""
            "{exe}" "%1"
            """;
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\Starward", "", "URL:Starward Protocol");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\Starward", "URL Protocol", "");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\Starward\DefaultIcon", "", "Starward.exe,1");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\Starward\Shell\Open\Command", "", command);
    }


    public static void RegisterHypLoginProtocol()
    {
        UnregisterHypLoginProtocol();
        string exe = AppConfig.StarwardExecutePath;
        string command = $"""
            "{exe}" "%1"
            """;
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\starward-hyp-login", "", "URL:Starward Protocol");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\starward-hyp-login", "URL Protocol", "");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\starward-hyp-login\DefaultIcon", "", "Starward.exe,1");
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\Classes\starward-hyp-login\Shell\Open\Command", "", command);
    }



    public static void UnregisterHypLoginProtocol()
    {
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\starward-hyp-login", false);
    }


    public static void UnregisterProtocol()
    {
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Starward", false);
    }



    public static GameId? ResolveGameId(string? bizOrId)
    {
        if (string.IsNullOrWhiteSpace(bizOrId))
        {
            return null;
        }
        string key = bizOrId.Trim();
        if (GameBiz.TryParse(key, out GameBiz biz) && GameId.FromGameBiz(biz) is GameId nativeId)
        {
            return nativeId;
        }
        return AppConfig.GetService<PlatformRegistry>().TryResolveGameId(key);
    }

    public static async Task<bool> HandleUrlProtocolAsync(string url)
    {
        var log = AppConfig.GetLogger<UrlProtocolService>();
        bool silent = false;
        try
        {
            if (Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out Uri? uri))
            {
                var kvs = HttpUtility.ParseQueryString(uri.Query);
                silent = string.Equals(kvs["silent"], "1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kvs["silent"], "true", StringComparison.OrdinalIgnoreCase);

                if (uri.Host is "startgame")
                {
                    if (ResolveGameId(uri.AbsolutePath.Trim('/')) is GameId gameId)
                    {
                        string? installPath = kvs["install_path"];
                        await AppConfig.GetService<GameLauncherService>().StartGameAsync(gameId, installPath);
                    }
                    else
                    {
                        throw new ArgumentException($"Cannot parse the game_biz \"{uri.AbsolutePath.Trim('/')}\".");
                    }
                    return true;
                }
                if (uri.Host is "playtime")
                {
                    if (ResolveGameId(uri.AbsolutePath.Trim('/')) is GameId gameId)
                    {
                        if (int.TryParse(kvs["pid"], out int pid))
                        {
                            await AppConfig.GetService<PlayTimeRecordService>().StartProcessToLogAsync(gameId, pid);
                        }
                        else
                        {
                            await AppConfig.GetService<PlayTimeRecordService>().StartProcessToLogAsync(gameId);
                        }
                    }
                    else
                    {
                        throw new ArgumentException($"Cannot parse the game_biz \"{uri.AbsolutePath.Trim('/')}\".");
                    }
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Handle url protocol");
            if (!silent)
            {
                User32.MessageBox(HWND.NULL, ex.Message, "Starward");
            }
            return true;
        }
        return false;
    }


}
