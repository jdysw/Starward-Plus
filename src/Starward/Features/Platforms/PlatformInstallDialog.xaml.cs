using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core.HoYoPlay;
using Starward.Features.GameLauncher;
using Starward.Features.GameSelector;
using Starward.Helpers;
using Starward.Platforms;
using Starward.Platforms.Install;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Platforms;

public sealed partial class PlatformInstallDialog : ContentDialog
{
    public GameId CurrentGameId { get; set; } = null!;

    public string? InitialInstallPath { get; set; }

    public bool IsPredownload { get; set; }

    public bool InstallCompleted { get; private set; }

    private PlatformInstallPlan? _plan;
    private CancellationTokenSource? _cts;
    private bool _isRunning;

    public PlatformInstallDialog()
    {
        InitializeComponent();
        Loaded += PlatformInstallDialog_Loaded;
        Closing += PlatformInstallDialog_Closing;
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
            _plan = IsPredownload
                ? await installable.BuildPredownloadPlanAsync(CurrentGameId, localVer)
                : await installable.BuildInstallPlanAsync(CurrentGameId, localVer);
            if (_plan is null || _plan.Items.Count == 0)
            {
                ShowError(IsPredownload
                    ? "当前暂无可用的官方预下载资源清单。"
                    : "官方接口未返回可下载的资源清单，请稍后重试或定位本地已有客户端。");
                return;
            }

            Title = IsPredownload ? $"预下载 · {_plan.GameName}" : $"下载 / 更新 · {_plan.GameName}";
            string sizeStr = FormatBytes(_plan.TotalBytes);
            TextBlock_HeaderInfo.Text = $"目标版本：v{_plan.TargetVersion}  ·  共 {_plan.Items.Count} 个文件  ·  总计 {sizeStr}（已校验文件会自动跳过）";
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
        args.Cancel = true;

        if (_isRunning)
        {
            _cts?.Cancel();
            return;
        }

        if (_plan is null)
        {
            return;
        }

        string dir = TextBox_InstallDir.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(dir))
        {
            ShowError("请先选择游戏安装目录。");
            return;
        }

        TextBlock_Error.Visibility = Visibility.Collapsed;
        Panel_Progress.Visibility = Visibility.Visible;
        TextBox_InstallDir.IsEnabled = false;
        Button_PickFolder.IsEnabled = false;
        PrimaryButtonText = "取消下载";
        _isRunning = true;
        _cts = new CancellationTokenSource();

        try
        {
            var runner = AppConfig.GetService<PlatformInstallRunner>();
            var progress = new Progress<PlatformInstallProgress>(p =>
            {
                ProgressBar_Download.Value = p.Percent;
                TextBlock_ProgressDetail.Text = $"{p.Percent:F1}%  ({FormatBytes(p.CompletedBytes)} / {FormatBytes(p.TotalBytes)})  ·  文件 {p.CompletedFiles}/{p.TotalFiles}";
                TextBlock_Speed.Text = p.BytesPerSecond > 0 ? $"{FormatBytes((long)p.BytesPerSecond)}/s" : "";
                TextBlock_CurrentFile.Text = p.StatusText;
            });

            await runner.ExecuteAsync(_plan, dir, progress, maxConcurrency: 4, cancellationToken: _cts.Token);

            // Persist install path and notify launcher page
            string relativePath = GameLauncherService.GetRelativePathIfInRemovableStorage(dir, out bool removable);
            GameEntryService.SetInstallPath(CurrentGameId, PlatformIds.LauncherMultiPlatform, relativePath, removable);
            if (LauncherConfigModel.FromId(PlatformIds.LauncherMultiPlatform) is LauncherConfigModel lm)
            {
                WeakReferenceMessenger.Default.Send(new PinGameIconMessage(CurrentGameId, lm, true));
            }
            WeakReferenceMessenger.Default.Send(new GameInstallPathChangedMessage());

            InstallCompleted = true;
            _isRunning = false;
            Hide();
        }
        catch (OperationCanceledException)
        {
            ShowError("下载已暂停/取消（已下载的分片已保留，下次可断点续传）。");
        }
        catch (Exception ex)
        {
            ShowError($"下载失败：{ex.Message}");
        }
        finally
        {
            _isRunning = false;
            TextBox_InstallDir.IsEnabled = true;
            Button_PickFolder.IsEnabled = true;
            PrimaryButtonText = "开始下载";
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void PlatformInstallDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_isRunning)
        {
            _cts?.Cancel();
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
