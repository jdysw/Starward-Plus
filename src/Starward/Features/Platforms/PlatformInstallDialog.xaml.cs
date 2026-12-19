using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameInstall;
using Starward.Helpers;
using Starward.Platforms;
using Starward.Platforms.Hypergryph;
using Starward.Platforms.Install;
using Starward.Platforms.Kuro;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Starward.Features.Platforms;

/// <summary>
/// First-time install folder-picker dialog for third-party games (mirrors upstream InstallGameDialog).
/// Clicking "开始下载" hands off immediately to the background GameInstallService and closes the dialog
/// so download progress renders natively in the bottom-right StartGameButton.
/// </summary>
public sealed partial class PlatformInstallDialog : ContentDialog
{
    private KuroPlatformProvider? _kuroProvider;
    private PlatformInstallPlan? _currentPlan;
    private string? _localVersion;
    private bool _isInitializingTier;
    private string _selectedTier = "hd";

    public GameId CurrentGameId { get; set; } = null!;

    public string? InitialInstallPath { get; set; }

    public bool IsPredownload { get; set; }

    public PlatformInstallDialog()
    {
        InitializeComponent();
        Loaded += PlatformInstallDialog_Loaded;
        TextBox_InstallDir.TextChanged += (_, _) => ValidateTargetDirectory();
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
            _localVersion = localVer;

            if (installable is KuroPlatformProvider kuro)
            {
                _kuroProvider = kuro;
                InitializeKuroQualityTierSelector(kuro);
                await LoadKuroPlanForTierAsync(_selectedTier);
                return;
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

            _currentPlan = plan;
            Title = IsPredownload ? $"预下载 · {plan.GameName}" : $"安装游戏 · {plan.GameName}";
            string sizeStr = FormatBytes(plan.TotalBytes);
            TextBlock_HeaderInfo.Text = $"目标版本：v{plan.TargetVersion}  ·  共 {plan.Items.Count} 个文件  ·  总计 {sizeStr}（将在后台下载）";
            ValidateTargetDirectory();
        }
        catch (Exception ex)
        {
            ShowError($"获取官方下载清单失败：{ex.Message}");
        }
    }

    private void InitializeKuroQualityTierSelector(KuroPlatformProvider kuro)
    {
        _isInitializingTier = true;
        try
        {
            string? saved = AppConfig.GetKuroQualityLevel(CurrentGameId);
            if (!string.IsNullOrWhiteSpace(saved))
            {
                kuro.SetPreferredQualityTier(CurrentGameId, saved);
            }
            _selectedTier = kuro.ResolveEffectiveLaunchTier(CurrentGameId, InitialInstallPath);
            var installedTiers = KuroPlatformProvider.GetLocalInstalledTiers(InitialInstallPath);

            ComboBox_QualityTier.Items.Clear();
            string[] tiers = ["uhd", "hd", "sd"];
            ComboBoxItem? selectedItem = null;
            foreach (string tier in tiers)
            {
                bool isInstalled = installedTiers.Contains(tier, StringComparer.OrdinalIgnoreCase);
                string suffix = isInstalled ? " [已安装]" : string.Empty;
                var item = new ComboBoxItem
                {
                    Tag = tier,
                    Content = $"{KuroPlatformProvider.GetTierDisplayName(tier)}{suffix} — {KuroPlatformProvider.GetTierDescription(tier)}",
                };
                ComboBox_QualityTier.Items.Add(item);
                if (string.Equals(tier, _selectedTier, StringComparison.OrdinalIgnoreCase))
                {
                    selectedItem = item;
                }
            }
            ComboBox_QualityTier.SelectedItem = selectedItem ?? ComboBox_QualityTier.Items.FirstOrDefault();
            Panel_QualityTier.Visibility = Visibility.Visible;
        }
        finally
        {
            _isInitializingTier = false;
        }
    }

    private async void ComboBox_QualityTier_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingTier || _kuroProvider is null)
        {
            return;
        }
        if (ComboBox_QualityTier.SelectedItem is ComboBoxItem item && item.Tag is string tier)
        {
            _selectedTier = KuroPlatformProvider.NormalizeQualityTier(tier);
            await LoadKuroPlanForTierAsync(_selectedTier);
        }
    }

    private async Task LoadKuroPlanForTierAsync(string tier)
    {
        if (_kuroProvider is null)
        {
            return;
        }
        IsPrimaryButtonEnabled = false;
        _currentPlan = null;
        TextBlock_Error.Visibility = Visibility.Collapsed;
        TextBlock_HeaderInfo.Text = $"正在获取 {KuroPlatformProvider.GetTierDisplayName(tier)} {(IsPredownload ? "预下载" : "安装")}清单...";
        try
        {
            var plan = IsPredownload
                ? await _kuroProvider.BuildPredownloadPlanForTierAsync(CurrentGameId, _localVersion, tier)
                : await _kuroProvider.BuildInstallPlanForTierAsync(CurrentGameId, _localVersion, tier);
            if (plan is null || plan.Items.Count == 0)
            {
                ShowError(IsPredownload
                    ? $"当前暂无 {KuroPlatformProvider.GetTierDisplayName(tier)} 的官方预下载清单。"
                    : $"官方接口未返回 {KuroPlatformProvider.GetTierDisplayName(tier)} 的可下载资源清单，请尝试其他画质档位或稍后重试。");
                return;
            }
            _currentPlan = plan;
            Title = IsPredownload ? $"预下载 · {plan.GameName}" : $"安装游戏 · {plan.GameName}";
            string sizeStr = FormatBytes(plan.TotalBytes);
            TextBlock_HeaderInfo.Text = $"目标版本：v{plan.TargetVersion}  ·  共 {plan.Items.Count} 个文件  ·  总计 {sizeStr}（将在后台下载）";
            ValidateTargetDirectory();
        }
        catch (Exception ex)
        {
            ShowError($"获取 {KuroPlatformProvider.GetTierDisplayName(tier)} 下载清单失败：{ex.Message}");
        }
    }

    private void ValidateTargetDirectory()
    {
        if (_currentPlan is null)
        {
            IsPrimaryButtonEnabled = false;
            return;
        }

        string dir = TextBox_InstallDir.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dir))
        {
            TextBlock_Error.Visibility = Visibility.Collapsed;
            IsPrimaryButtonEnabled = true;
            return;
        }

        var disk = PlatformInstallRunner.CheckDiskSpace(dir, _currentPlan);
        if (!disk.Sufficient && disk.AvailableBytes >= 0)
        {
            ShowError($"目标磁盘（{disk.DriveRoot}）剩余空间不足：当前可用 {FormatBytes(disk.AvailableBytes)}，预计至少需要 {FormatBytes(disk.RequiredBytes)}。请更换磁盘或清理空间后重试。");
            IsPrimaryButtonEnabled = false;
            return;
        }

        bool isBilibili = false;
        if (CurrentGameId == PlatformIds.WuwaCN)
        {
            (_, isBilibili) = KuroPlatformProvider.DetectLocalChannel(dir);
        }
        else if (CurrentGameId == PlatformIds.EndfieldCN || CurrentGameId == PlatformIds.ArknightsCN)
        {
            (_, isBilibili) = HypergryphPlatformProvider.DetectLocalChannel(dir);
        }

        if (isBilibili)
        {
            ShowError("提示：检测到目标目录为 Bilibili 渠道服，直接拉取官服资源可能覆盖渠道 SDK 文件，请确认后再继续。");
        }
        else
        {
            TextBlock_Error.Visibility = Visibility.Collapsed;
        }

        IsPrimaryButtonEnabled = true;
    }

    private async void Button_PickFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? folder = await FileDialogHelper.PickFolderAsync(this.XamlRoot);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                TextBox_InstallDir.Text = folder;
                ValidateTargetDirectory();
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

            if (_currentPlan is not null)
            {
                var disk = PlatformInstallRunner.CheckDiskSpace(dir, _currentPlan);
                if (!disk.Sufficient && disk.AvailableBytes >= 0)
                {
                    args.Cancel = true;
                    ShowError($"目标磁盘（{disk.DriveRoot}）剩余空间不足：当前可用 {FormatBytes(disk.AvailableBytes)}，预计至少需要 {FormatBytes(disk.RequiredBytes)}。");
                    return;
                }
            }

            if (_kuroProvider is not null)
            {
                AppConfig.SetKuroQualityLevel(CurrentGameId, _selectedTier);
                _kuroProvider.SetPreferredQualityTier(CurrentGameId, _selectedTier);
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
