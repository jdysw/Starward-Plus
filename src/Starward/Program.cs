global using Starward.Language;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppLifecycle;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameLauncher;
using Starward.Features.RPC;
using Starward.Features.UrlProtocol;
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Starward;

#if DISABLE_XAML_GENERATED_MAIN

/// <summary>
/// Program class
/// </summary>
public static class Program
{


    [global::System.CodeDom.Compiler.GeneratedCodeAttribute("Microsoft.UI.Xaml.Markup.Compiler", " 3.0.0.2609")]
    //[global::System.Diagnostics.DebuggerNonUserCodeAttribute()]
    [global::System.STAThreadAttribute]
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal;

        AppConfig.IsWidgetProviderProcess = args.Length > 0 && args[0] is "-WidgetComServer";

        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        AppConfig.CheckEnviroment();
        HandleStartupAsync(args).GetAwaiter().GetResult();

        global::Microsoft.UI.Xaml.Application.Start((p) =>
        {
            var context = new global::Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(global::Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            global::System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }


    private static async Task HandleStartupAsync(string[] args)
    {
        if (args.Length is 0)
        {
            return;
        }
        string firstArg = args[0].ToLower();
        if (firstArg is "endfield-launch")
        {
            int exitCode = EndfieldDirectLauncher.RunElevatedCli(args);
            Environment.Exit(exitCode);
        }
        if (AppConfig.UserDataFolder is null)
        {
            return;
        }
        IConfiguration config = new ConfigurationBuilder().AddCommandLine(args).Build();
        if (firstArg is "rpc")
        {
            RpcRunner.Run(args);
            Environment.Exit(0);
        }
        if (firstArg is "playtime")
        {
            int pid = config.GetValue<int>("pid");
            GameBiz biz = (GameBiz)config.GetValue<string>("biz");
            if (pid > 0)
            {
                using var lifetime = Features.PlayTime.PlayTimeSession.OpenInherited();
                var playtime = AppConfig.GetService<Features.PlayTime.PlayTimeRecordService>();
                await playtime.LogPlayTimeAsync(biz, pid);
            }
            Environment.Exit(0);
        }

        if (firstArg is "startgame")
        {
            try
            {
                string? bizOrId = config.GetValue<string>("biz") ?? config.GetValue<string>("game") ?? (args.Length > 1 && !args[1].StartsWith('-') ? args[1] : null);
                string? installPath = config.GetValue<string>("install_path") ?? config.GetValue<string>("install-path");
                GameId? gameId = UrlProtocolService.ResolveGameId(bizOrId);
                if (gameId is not null)
                {
                    var process = await AppConfig.GetService<GameLauncherService>().StartGameAsync(gameId, installPath);
                    Environment.Exit(process is not null ? 0 : 1);
                }
            }
            catch (Exception ex)
            {
                AppConfig.GetLogger<GameLauncherService>().LogError(ex, "CLI startgame failed");
            }
            Environment.Exit(1);
        }

        if (firstArg.StartsWith("starward://"))
        {
            if (await UrlProtocolService.HandleUrlProtocolAsync(args[0]))
            {
                Environment.Exit(0);
            }
        }

        if (firstArg.StartsWith("starward-hyp-login://"))
        {
            try
            {
                var main = AppInstance.FindOrRegisterForKey("Starward.Main");
                if (!main.IsCurrent)
                {
                    await main.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                }
            }
            finally
            {
                Environment.Exit(0);
            }
        }
    }




    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        string logFile = AppConfig.LogFile;
        if (string.IsNullOrWhiteSpace(logFile))
        {
            string logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Starward", "log");
            Directory.CreateDirectory(logFolder);
            logFile = Path.Combine(logFolder, $"Starward_{DateTime.Now:yyMMdd}.log");
        }
        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Program Crash:");
        sb.AppendLine(e.ExceptionObject.ToString());
        if (e.ExceptionObject is Exception { Data.Count: > 0 } ex)
        {
            foreach (DictionaryEntry item in ex.Data)
            {
                sb.AppendLine($"{item.Key}: {item.Value}");
            }
        }
        using var fs = File.Open(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var sw = new StreamWriter(fs);
        sw.Write(sb);
    }
}

#endif


