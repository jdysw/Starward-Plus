using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameInstall;
using Starward.Helpers;
using Starward.Platforms;
using Starward.Platforms.Install;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Starward.Features.Platforms;

/// <summary>
/// First-time install folder-picker dialog for third-party games (mirrors upstream InstallGameDialog).
/// Clicking "开始下载" hands off immediately to the background GameInstallService and closes the dialog
/// so download progress renders natively in the bottom-right StartGameButton.
/// </summary>
public sealed partial class PlatformInstallDialog : ContentDialog
{
    public GameId CurrentGameId { get; set; } = null!;

    public string? InitialInstallPath { get; set; }

    public bool IsPredownload { get; set; }

    public PlatformInstallDialog()
    {
        InitializeComponent();
        Loaded += PlatformInstallDialog_Loaded;
    }

    public static async Task<bool> TryShowForThirdPartyAsync(GameId gameId, string? installPath, XamlRoot xamlRoot, bool isPredownload = false)
    {
        var registry = AppConfig.GetService<PlatformRegistry>();
        if (!registry.IsThirdPartyGame(gameId))
        {
            return false;
        }
        await new PlatformInstallDialog
        {
            CurrentGameId = gameId,
            InitialInstallPath = installPath,
            IsPredownload = isPredownload,
            XamlRoot = xamlRoot,
        }.ShowAsync();
        return true;
    }

    private async void PlatformInstallDialog_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(InitialInstallPath))
        {
            TextBox_InstallDir.Text = InitialInstallPath;
        }
        IsPrimaryButtonEnabled = false;

        try
        {
            var registry = AppConfig.GetService<PlatformRegistry>();
            if (registry.ResolveByGameId(CurrentGameId) is not IPlatformInstallableProvider installable)
            {
                ShowError("该游戏暂未接入官方自动下载协议，请点击「定位游戏」选择已安装的本地目录。");
                return;
            }

            string? localVer = null;
            if (!string.IsNullOrWhiteSpace(InitialInstallPath))
            {
                var (_, v) = await registry.TryGetLocalVersionAsync(CurrentGameId, InitialInstallPath);
                localVer = v?.ToString();
            }
            var plan = IsPredownload
                ? await installable.BuildPredownloadPlanAsync(CurrentGameId, localVer)
                : await installable.BuildInstallPlanAsync(CurrentGameId, localVer);
            if (plan is null || plan.Items.Count == 0)
            {
                ShowError(IsPredownload
                    ? "当前暂无可用的官方预下载资源清单。"
                    : "官方接口未返回可下载的资源清单，请稍后重试或定位本地已有客户端。");
                return;
            }

            Title = IsPredownload ? $"预下载 · {plan.GameName}" : $"安装游戏 · {plan.GameName}";
            string sizeStr = FormatBytes(plan.TotalBytes);
            TextBlock_HeaderInfo.Text = $"目标版本：v{plan.TargetVersion}  ·  共 {plan.Items.Count} 个文件  ·  总计 {sizeStr}（将在后台下载）";
            IsPrimaryButtonEnabled = true;
        }
        catch (Exception ex)
        {
            ShowError($"获取官方下载清单失败：{ex.Message}");
        }
    }

    private async void Button_PickFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? folder = await FileDialogHelper.PickFolderAsync(this.XamlRoot);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                TextBox_InstallDir.Text = folder;
            }
        }
        catch { }
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            string dir = TextBox_InstallDir.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(dir))
            {
                args.Cancel = true;
                ShowError("请先选择游戏安装目录。");
                return;
            }

            Directory.CreateDirectory(dir);
            var installService = AppConfig.GetService<GameInstallService>();
            var task = IsPredownload
                ? await installService.StartPredownloadAsync(CurrentGameId, dir, default)
                : await installService.StartInstallAsync(CurrentGameId, dir, "", AudioLanguage.None, default);

            if (task is not null)
            {
                WeakReferenceMessenger.Default.Send(new GameInstallTaskStartedMessage(task));
            }
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            ShowError($"启动后台下载失败：{ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void ShowError(string message)
    {
        TextBlock_Error.Text = message;
        TextBlock_Error.Visibility = Visibility.Visible;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F2} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):F1} KB";
        return $"{bytes} B";
    }
}
