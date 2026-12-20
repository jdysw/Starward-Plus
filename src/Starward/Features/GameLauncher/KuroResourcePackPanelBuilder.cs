using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameInstall;
using Starward.Platforms.Install;
using Starward.Platforms.Kuro;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

/// <summary>
/// Pure-C# WinUI 3 panel for Wuthering Waves (CN &amp; Global) inside GameLauncherSettingDialog:
/// - Channel detection (Official vs Bilibili)
/// - DirectX 11 launch toggle (-dx11)
/// - UHD / HD / SD resource pack selection, download, and inline two-step deletion
/// - Shader cache &amp; game logs cleanup + obsolete file scanner (with inline confirmation)
/// - Third-party download concurrency &amp; global speed limit summary
/// </summary>
internal sealed class KuroResourcePackPanel
{
    private enum PendingConfirmAction
    {
        None,
        DeleteTier,
        ClearCacheAndLogs,
        DeleteObsoleteFiles,
    }

    private readonly GameId _gameId;
    private readonly KuroPlatformProvider _kuroProvider;
    private readonly GameInstallService _installService;
    private readonly Func<string?> _getInstallPath;
    private readonly Action _closeDialog;
    private readonly Action? _onDiskChanged;

    private readonly StackPanel _root;
    private readonly Border _channelWarningBar;
    private readonly TextBlock _channelText;
    private readonly ToggleSwitch _dx11Toggle;
    private readonly TextBlock _statusText;
    private readonly StackPanel _listPanel;
    private readonly TextBlock _cacheStatsText;
    private readonly Button _clearCacheButton;
    private readonly Button _scanObsoleteButton;
    private readonly ComboBox _concurrencyCombo;
    private readonly TextBlock _speedLimitHint;
    private readonly Border _confirmBar;
    private readonly TextBlock _confirmText;
    private readonly Button _confirmButton;
    private readonly TextBlock _feedbackText;

    private IReadOnlyList<KuroResourcePackInfo> _packs = Array.Empty<KuroResourcePackInfo>();
    private IReadOnlyList<ObsoleteFileEntry> _pendingObsoleteFiles = Array.Empty<ObsoleteFileEntry>();
    private KuroResourcePackInfo? _pendingDeletePack;
    private PendingConfirmAction _pendingAction = PendingConfirmAction.None;
    private bool _isInitializingControls;
    private bool _isBusy;

    public UIElement RootElement => _root;

    public KuroResourcePackPanel(
        GameId gameId,
        KuroPlatformProvider kuroProvider,
        GameInstallService installService,
        Func<string?> getInstallPath,
        Action closeDialog,
        Action? onDiskChanged = null)
    {
        _gameId = gameId;
        _kuroProvider = kuroProvider;
        _installService = installService;
        _getInstallPath = getInstallPath;
        _closeDialog = closeDialog;
        _onDiskChanged = onDiskChanged;

        _root = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 12, 0, 0),
        };

        // Channel detection banner
        _channelText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        _channelWarningBar = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1),
            Background = GetThemeBrush("SystemFillColorCautionBackgroundBrush"),
            BorderBrush = GetThemeBrush("SystemFillColorCautionBrush"),
            Visibility = Visibility.Collapsed,
            Child = _channelText,
        };
        _root.Children.Add(_channelWarningBar);

        // DX11 launch option
        _dx11Toggle = new ToggleSwitch
        {
            Header = "使用 DirectX 11 启动（-dx11）",
            OnContent = "已启用（解决部分显卡 DX12 闪退或卡顿）",
            OffContent = "默认使用 DirectX 12",
            IsOn = AppConfig.GetKuroUseDx11(_gameId),
        };
        _dx11Toggle.Toggled += (_, _) =>
        {
            if (_isInitializingControls) return;
            bool enabled = _dx11Toggle.IsOn;
            AppConfig.SetKuroUseDx11(_gameId, enabled);
            _kuroProvider.SetUseDx11(_gameId, enabled);
            ShowFeedback(enabled ? "已开启 DirectX 11 启动（-dx11），下次启动游戏生效。" : "已恢复默认 DirectX 12 启动。");
        };
        _root.Children.Add(_dx11Toggle);

        // Resource pack header
        _root.Children.Add(new TextBlock
        {
            Text = "画质资源包管理（超清 / 高清 / 标清）",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0),
        });

        _root.Children.Add(new TextBlock
        {
            Text = "选择要启动或下载的画质资源包（-krqlv）。下载或切换其他画质包时，目录中已安装的其他版本资源包会自动保留，仅在您手动确认删除后才会清理。",
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        _statusText = new TextBlock
        {
            Text = "正在检测本地与官方画质资源包...",
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        _root.Children.Add(_statusText);

        _listPanel = new StackPanel { Spacing = 8 };
        _root.Children.Add(_listPanel);

        // Maintenance & Cache cleanup card
        _cacheStatsText = new TextBlock
        {
            Text = "正在计算着色器缓存与日志占用...",
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        _clearCacheButton = new Button { Content = "清理着色器缓存与日志" };
        _clearCacheButton.Click += (_, _) => ShowClearCacheConfirmation();

        _scanObsoleteButton = new Button { Content = "扫描旧版本残留文件" };
        _scanObsoleteButton.Click += async (_, _) => await ScanObsoleteFilesAsync();

        var maintButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
        };
        maintButtons.Children.Add(_clearCacheButton);
        maintButtons.Children.Add(_scanObsoleteButton);

        var maintStack = new StackPanel { Spacing = 6 };
        maintStack.Children.Add(new TextBlock
        {
            Text = "磁盘维护与缓存清理",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        maintStack.Children.Add(_cacheStatsText);
        maintStack.Children.Add(maintButtons);

        _root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Background = GetThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush"),
            Child = maintStack,
        });

        // Download concurrency & speed limit info
        _concurrencyCombo = new ComboBox
        {
            Header = "第三方下载并发线程数",
            MinWidth = 140,
        };
        _isInitializingControls = true;
        int currentConc = AppConfig.PlatformDownloadConcurrency;
        foreach (int c in new[] { 2, 4, 6, 8 })
        {
            var item = new ComboBoxItem { Tag = c, Content = $"{c} 线程" };
            _concurrencyCombo.Items.Add(item);
            if (c == currentConc) _concurrencyCombo.SelectedItem = item;
        }
        if (_concurrencyCombo.SelectedItem is null) _concurrencyCombo.SelectedIndex = 1;
        _isInitializingControls = false;
        _concurrencyCombo.SelectionChanged += (_, _) =>
        {
            if (_isInitializingControls) return;
            if (_concurrencyCombo.SelectedItem is ComboBoxItem item && item.Tag is int c)
            {
                AppConfig.PlatformDownloadConcurrency = c;
                ShowFeedback($"已将第三方下载并发数设置为 {c} 线程，下次下载任务生效。");
            }
        };

        int limitKb = AppConfig.SpeedLimitKBPerSecond;
        _speedLimitHint = new TextBlock
        {
            Text = limitKb > 0
                ? $"当前全局下载限速：{limitKb} KB/s（可在 Starward「设置 → 下载设置」修改，第三方下载实时生效）"
                : "当前全局下载限速：不限速（可在 Starward「设置 → 下载设置」配置，第三方下载实时生效）",
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        var dlStack = new StackPanel { Spacing = 6 };
        dlStack.Children.Add(_concurrencyCombo);
        dlStack.Children.Add(_speedLimitHint);
        _root.Children.Add(dlStack);

        // Unified inline two-step confirmation bar (avoids nested ContentDialog crash in WinUI 3)
        _confirmText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        _confirmButton = new Button { Content = "确认执行" };
        _confirmButton.Click += ConfirmButton_Click;

        var cancelButton = new Button { Content = "取消" };
        cancelButton.Click += (_, _) => HideConfirmation();

        var confirmBtnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };
        confirmBtnRow.Children.Add(_confirmButton);
        confirmBtnRow.Children.Add(cancelButton);

        var confirmStack = new StackPanel { Spacing = 4 };
        confirmStack.Children.Add(_confirmText);
        confirmStack.Children.Add(confirmBtnRow);

        _confirmBar = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Background = GetThemeBrush("SystemFillColorCautionBackgroundBrush"),
            BorderBrush = GetThemeBrush("SystemFillColorCautionBrush"),
            Visibility = Visibility.Collapsed,
            Child = confirmStack,
        };
        _root.Children.Add(_confirmBar);

        _feedbackText = new TextBlock
        {
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        _root.Children.Add(_feedbackText);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        string? installPath = _getInstallPath();
        string? saved = AppConfig.GetKuroQualityLevel(_gameId);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            _kuroProvider.SetPreferredQualityTier(_gameId, saved);
        }

        _isInitializingControls = true;
        _dx11Toggle.IsOn = AppConfig.GetKuroUseDx11(_gameId);
        _isInitializingControls = false;

        UpdateChannelAndCacheStats(installPath);

        try
        {
            _packs = await _kuroProvider.GetResourcePacksAsync(_gameId, installPath, cancellationToken);
            string effectiveTier = _kuroProvider.ResolveEffectiveLaunchTier(_gameId, installPath);
            _kuroProvider.SetPreferredQualityTier(_gameId, effectiveTier);
            Render(installPath, effectiveTier);
        }
        catch (Exception ex)
        {
            _statusText.Text = $"加载画质资源包信息失败：{ex.Message}";
        }
    }

    private void UpdateChannelAndCacheStats(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            _channelWarningBar.Visibility = Visibility.Collapsed;
            _cacheStatsText.Text = "未定位游戏安装目录，无法统计缓存与日志大小。";
            _clearCacheButton.IsEnabled = false;
            _scanObsoleteButton.IsEnabled = false;
            return;
        }

        var (channelName, isBilibili) = KuroPlatformProvider.DetectLocalChannel(installPath);
        if (isBilibili)
        {
            _channelText.Text = $"检测到当前目录为 {channelName}。Starward 仅拉取官服更新清单，请避免在 B 服目录执行官服下载或修复以免覆盖渠道 SDK。";
            _channelWarningBar.Visibility = Visibility.Visible;
        }
        else
        {
            _channelWarningBar.Visibility = Visibility.Collapsed;
        }

        var (logBytes, shaderBytes) = KuroPlatformProvider.GetCacheAndLogStats(installPath);
        _cacheStatsText.Text = $"本地渠道：{channelName}  ·  游戏日志：{FormatBytes(logBytes)}  ·  着色器缓存：{FormatBytes(shaderBytes)}";
        _clearCacheButton.IsEnabled = !_isBusy && (logBytes + shaderBytes > 0);
        _scanObsoleteButton.IsEnabled = !_isBusy;
    }

    private void Render(string? installPath, string activeTier)
    {
        int installedCount = _packs.Count(p => p.IsInstalledLocally);
        long totalLocalBytes = _packs.Where(p => p.IsInstalledLocally).Sum(p => p.LocalBytes);
        string activeName = KuroPlatformProvider.GetTierDisplayName(activeTier);

        _statusText.Text = string.IsNullOrWhiteSpace(installPath)
            ? $"当前启动档位：{activeName}（未定位游戏安装目录，请先在上方定位或安装游戏）"
            : $"当前启动档位：{activeName}  ·  本地已保留 {installedCount} 个画质包（共 {FormatBytes(totalLocalBytes)}）";

        _listPanel.Children.Clear();
        foreach (var pack in _packs)
        {
            bool isActive = string.Equals(pack.Tier, activeTier, StringComparison.OrdinalIgnoreCase);
            _listPanel.Children.Add(BuildPackCard(pack, isActive, installPath));
        }
    }

    private Border BuildPackCard(KuroResourcePackInfo pack, bool isActive, string? installPath)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 4 };
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headerRow.Children.Add(new TextBlock
        {
            Text = pack.DisplayName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (isActive) headerRow.Children.Add(BuildBadge("当前启动", isAccent: true));
        headerRow.Children.Add(BuildBadge(pack.IsInstalledLocally ? $"已安装 · {FormatBytes(pack.LocalBytes)}" : "未安装", isAccent: false));
        left.Children.Add(headerRow);

        string detail = pack.Description;
        if (!string.IsNullOrWhiteSpace(pack.Version)) detail += $"  ·  v{pack.Version}";
        if (pack.RemoteBytes > 0) detail += $"  ·  官方包约 {FormatBytes(pack.RemoteBytes)}";
        left.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        left.Children.Add(new TextBlock
        {
            Text = $"目录：{pack.LocalRelativePath}",
            FontSize = 11,
            Foreground = GetThemeBrush("TextFillColorTertiaryBrush"),
        });

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (pack.IsInstalledLocally && !isActive)
        {
            var useBtn = new Button { Content = "设为启动", IsEnabled = !_isBusy };
            useBtn.Click += (_, _) => OnSelectActiveTier(pack);
            actions.Children.Add(useBtn);
        }
        var downloadBtn = new Button
        {
            Content = pack.IsInstalledLocally ? "补全 / 更新" : "下载",
            IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(installPath),
        };
        downloadBtn.Click += async (_, _) => await OnDownloadTierAsync(pack);
        actions.Children.Add(downloadBtn);

        if (pack.IsInstalledLocally)
        {
            var deleteBtn = new Button { Content = "删除", IsEnabled = !_isBusy };
            deleteBtn.Click += (_, _) => ShowDeleteTierConfirmation(pack);
            actions.Children.Add(deleteBtn);
        }

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Background = GetThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetThemeBrush(isActive ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush"),
            Child = grid,
        };
    }

    private void OnSelectActiveTier(KuroResourcePackInfo pack)
    {
        HideConfirmation();
        AppConfig.SetKuroQualityLevel(_gameId, pack.Tier);
        _kuroProvider.SetPreferredQualityTier(_gameId, pack.Tier);
        ShowFeedback($"已将启动画质档位切换为 {pack.DisplayName}（-krqlv={pack.Tier}），其余已安装画质包保持不动。");
        Render(_getInstallPath(), pack.Tier);
    }

    private async Task OnDownloadTierAsync(KuroResourcePackInfo pack)
    {
        string? installPath = _getInstallPath();
        if (string.IsNullOrWhiteSpace(installPath) || _isBusy) return;

        HideConfirmation();
        _isBusy = true;
        try
        {
            Directory.CreateDirectory(installPath);
            AppConfig.SetKuroQualityLevel(_gameId, pack.Tier);
            _kuroProvider.SetPreferredQualityTier(_gameId, pack.Tier);

            var task = await _installService.StartInstallAsync(_gameId, installPath, "", AudioLanguage.None, default);
            if (task is not null)
            {
                WeakReferenceMessenger.Default.Send(new GameInstallTaskStartedMessage(task));
                _closeDialog();
            }
            else
            {
                ShowFeedback($"未能创建 {pack.DisplayName} 下载任务，请确认当前没有正在进行的下载。");
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"启动 {pack.DisplayName} 下载失败：{ex.Message}");
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void ShowDeleteTierConfirmation(KuroResourcePackInfo pack)
    {
        _pendingAction = PendingConfirmAction.DeleteTier;
        _pendingDeletePack = pack;
        int installedCount = _packs.Count(p => p.IsInstalledLocally);
        string warning = installedCount <= 1
            ? " 注意：这是当前目录中唯一已安装的画质包，删除后需重新下载才能正常启动游戏。"
            : string.Empty;
        _confirmText.Text = $"确认删除 {pack.DisplayName} 资源包？将仅删除 {pack.LocalRelativePath}（预计释放 {FormatBytes(pack.LocalBytes)}），不会影响游戏本体及其他已安装的画质包。{warning}";
        _confirmButton.Content = "确认删除";
        _confirmBar.Visibility = Visibility.Visible;
    }

    private void ShowClearCacheConfirmation()
    {
        string? installPath = _getInstallPath();
        if (string.IsNullOrWhiteSpace(installPath)) return;
        var (logBytes, shaderBytes) = KuroPlatformProvider.GetCacheAndLogStats(installPath);
        _pendingAction = PendingConfirmAction.ClearCacheAndLogs;
        _confirmText.Text = $"确认清理游戏日志（{FormatBytes(logBytes)}）与本地着色器缓存（{FormatBytes(shaderBytes)}）？清理后首次进游戏会重新编译着色器，不影响游戏账号与资源包。";
        _confirmButton.Content = "确认清理";
        _confirmBar.Visibility = Visibility.Visible;
    }

    private async Task ScanObsoleteFilesAsync()
    {
        string? installPath = _getInstallPath();
        if (string.IsNullOrWhiteSpace(installPath) || _isBusy) return;

        HideConfirmation();
        _isBusy = true;
        _scanObsoleteButton.IsEnabled = false;
        ShowFeedback("正在对比官方最新清单以扫描旧版本废弃文件...");
        try
        {
            string activeTier = _kuroProvider.ResolveEffectiveLaunchTier(_gameId, installPath);
            var latestPlan = await _kuroProvider.BuildInstallPlanForTierAsync(_gameId, null, activeTier);
            if (latestPlan is null)
            {
                ShowFeedback("无法获取官方最新资源清单，请稍后重试。");
                return;
            }
            var baseline = _kuroProvider.TryReadLocalManifest(_gameId, installPath);
            var obsolete = await Task.Run(() => PlatformInstallRunner.FindObsoleteFiles(
                installPath,
                latestPlan,
                baseline,
                KuroPlatformProvider.ProtectedQualityTierPrefixes));

            if (obsolete.Count == 0)
            {
                ShowFeedback("未发现可清理的旧版本废弃文件（所有画质资源包目录均受保护）。");
                return;
            }

            _pendingObsoleteFiles = obsolete;
            _pendingAction = PendingConfirmAction.DeleteObsoleteFiles;
            long totalSize = obsolete.Sum(x => x.Size);
            _confirmText.Text = $"扫描到 {obsolete.Count} 个旧版本废弃文件（预计释放 {FormatBytes(totalSize)}）。清理过程已排除全部 UHD/HD/SD 画质包目录，确认删除吗？";
            _confirmButton.Content = "确认清理";
            _confirmBar.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ShowFeedback($"扫描旧版本废弃文件失败：{ex.Message}");
        }
        finally
        {
            _isBusy = false;
            _scanObsoleteButton.IsEnabled = true;
        }
    }

    private void HideConfirmation()
    {
        _pendingAction = PendingConfirmAction.None;
        _pendingDeletePack = null;
        _pendingObsoleteFiles = Array.Empty<ObsoleteFileEntry>();
        _confirmBar.Visibility = Visibility.Collapsed;
    }

    private static bool IsWutheringWavesRunning()
    {
        try
        {
            return Process.GetProcessesByName("Client-Win64-Shipping").Length > 0
                || Process.GetProcessesByName("Wuthering Waves").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        string? installPath = _getInstallPath();
        if (string.IsNullOrWhiteSpace(installPath) || _isBusy || _pendingAction == PendingConfirmAction.None) return;

        if (IsWutheringWavesRunning())
        {
            ShowFeedback("检测到《鸣潮》正在运行，请先关闭游戏客户端后再执行删除或清理操作。");
            return;
        }

        var action = _pendingAction;
        var pack = _pendingDeletePack;
        var obsolete = _pendingObsoleteFiles;

        _isBusy = true;
        _confirmButton.IsEnabled = false;
        try
        {
            if (action == PendingConfirmAction.DeleteTier && pack is not null)
            {
                long freed = await Task.Run(() => KuroPlatformProvider.DeleteLocalResourcePack(installPath, pack.Tier));
                HideConfirmation();
                string effectiveTier = _kuroProvider.ResolveEffectiveLaunchTier(_gameId, installPath);
                AppConfig.SetKuroQualityLevel(_gameId, effectiveTier);
                _kuroProvider.SetPreferredQualityTier(_gameId, effectiveTier);
                _onDiskChanged?.Invoke();
                ShowFeedback($"已删除 {pack.DisplayName} 资源包，释放空间约 {FormatBytes(freed)}。当前启动档位：{KuroPlatformProvider.GetTierDisplayName(effectiveTier)}。");
                await RefreshAsync();
            }
            else if (action == PendingConfirmAction.ClearCacheAndLogs)
            {
                long freed = await Task.Run(() => KuroPlatformProvider.ClearCacheAndLogs(installPath, clearLogs: true, clearShaderCache: true));
                HideConfirmation();
                _onDiskChanged?.Invoke();
                UpdateChannelAndCacheStats(installPath);
                ShowFeedback($"已清理游戏日志与着色器缓存，释放空间约 {FormatBytes(freed)}。");
            }
            else if (action == PendingConfirmAction.DeleteObsoleteFiles && obsolete.Count > 0)
            {
                var (deletedCount, freed) = await Task.Run(() => PlatformInstallRunner.DeleteObsoleteFiles(
                    installPath,
                    obsolete.Select(x => x.RelativePath),
                    KuroPlatformProvider.ProtectedQualityTierPrefixes));
                HideConfirmation();
                _onDiskChanged?.Invoke();
                ShowFeedback($"已清理 {deletedCount} 个旧版本废弃文件，释放空间约 {FormatBytes(freed)}。");
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"操作失败：{ex.Message}");
        }
        finally
        {
            _confirmButton.IsEnabled = true;
            _isBusy = false;
        }
    }

    private void ShowFeedback(string message)
    {
        _feedbackText.Text = message;
        _feedbackText.Visibility = Visibility.Visible;
    }

    private static Border BuildBadge(string text, bool isAccent)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Background = GetThemeBrush(isAccent ? "AccentFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush"),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = GetThemeBrush(isAccent ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
            },
        };
    }

    private static Brush? GetThemeBrush(string key)
    {
        if (Application.Current?.Resources is ResourceDictionary res && res.TryGetValue(key, out object? val) && val is Brush brush)
        {
            return brush;
        }
        return null;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F2} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):F1} KB";
        return $"{bytes} B";
    }
}
