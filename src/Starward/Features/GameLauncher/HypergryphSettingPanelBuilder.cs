using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Starward.Core.HoYoPlay;
using Starward.Platforms;
using Starward.Platforms.Hypergryph;
using System;
using System.IO;

namespace Starward.Features.GameLauncher;

/// <summary>
/// Pure-C# WinUI 3 settings panel for Hypergryph games (Arknights: Endfield CN/Global &amp; Arknights CN)
/// mounted dynamically inside GameLauncherSettingDialog without modifying upstream XAML.
/// </summary>
internal sealed class HypergryphSettingPanel
{
    private readonly GameId _gameId;
    private readonly Func<string?> _getInstallPath;

    private readonly StackPanel _root;
    private readonly Border _channelWarningBar;
    private readonly TextBlock _channelText;
    private readonly ComboBox? _langCombo;
    private readonly ComboBox? _graphicsCombo;
    private readonly ComboBox _concurrencyCombo;
    private readonly TextBlock _feedbackText;
    private bool _isInitializing;

    public UIElement RootElement => _root;

    public HypergryphSettingPanel(GameId gameId, Func<string?> getInstallPath)
    {
        _gameId = gameId;
        _getInstallPath = getInstallPath;

        _root = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 12, 0, 0),
        };

        _root.Children.Add(new TextBlock
        {
            Text = "鹰角客户端启动与下载选项",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
        });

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

        _isInitializing = true;

        if (_gameId == PlatformIds.EndfieldCN || _gameId == PlatformIds.EndfieldGlobal)
        {
            _langCombo = new ComboBox
            {
                Header = "客户端文本语言（-launcher_lang）",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            (string Tag, string Label)[] langs =
            [
                ("auto", "跟随服务器默认（国服中文 / 国际服英文）"),
                ("zh-cn", "简体中文 (zh-cn)"),
                ("en-us", "English (en-us)"),
                ("ja-jp", "日本語 (ja-jp)"),
                ("ko-kr", "한국어 (ko-kr)"),
            ];
            string savedLang = AppConfig.GetEndfieldLaunchLang(_gameId) ?? "auto";
            foreach (var (tag, label) in langs)
            {
                var item = new ComboBoxItem { Tag = tag, Content = label };
                _langCombo.Items.Add(item);
                if (string.Equals(tag, savedLang, StringComparison.OrdinalIgnoreCase))
                {
                    _langCombo.SelectedItem = item;
                }
            }
            if (_langCombo.SelectedItem is null) _langCombo.SelectedIndex = 0;
            _langCombo.SelectionChanged += (_, _) =>
            {
                if (_isInitializing) return;
                if (_langCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                {
                    AppConfig.SetEndfieldLaunchLang(_gameId, tag == "auto" ? null : tag);
                    ShowFeedback($"已更新终末地启动语言为：{item.Content}");
                }
            };
            _root.Children.Add(_langCombo);

            _graphicsCombo = new ComboBox
            {
                Header = "图形渲染后端",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            (string Tag, string Label)[] apis =
            [
                ("auto", "自动默认"),
                ("dx11", "DirectX 11 (-force-d3d11)"),
                ("dx12", "DirectX 12 (-force-d3d12)"),
                ("vulkan", "Vulkan (-force-vulkan)"),
            ];
            string savedApi = AppConfig.GetEndfieldGraphicsApi(_gameId) ?? "auto";
            foreach (var (tag, label) in apis)
            {
                var item = new ComboBoxItem { Tag = tag, Content = label };
                _graphicsCombo.Items.Add(item);
                if (string.Equals(tag, savedApi, StringComparison.OrdinalIgnoreCase))
                {
                    _graphicsCombo.SelectedItem = item;
                }
            }
            if (_graphicsCombo.SelectedItem is null) _graphicsCombo.SelectedIndex = 0;
            _graphicsCombo.SelectionChanged += (_, _) =>
            {
                if (_isInitializing) return;
                if (_graphicsCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                {
                    AppConfig.SetEndfieldGraphicsApi(_gameId, tag == "auto" ? null : tag);
                    ShowFeedback($"已更新终末地渲染后端为：{item.Content}");
                }
            };
            _root.Children.Add(_graphicsCombo);
        }

        _concurrencyCombo = new ComboBox
        {
            Header = "第三方下载并发线程数",
            MinWidth = 140,
        };
        int currentConc = AppConfig.PlatformDownloadConcurrency;
        foreach (int c in new[] { 2, 4, 6, 8 })
        {
            var item = new ComboBoxItem { Tag = c, Content = $"{c} 线程" };
            _concurrencyCombo.Items.Add(item);
            if (c == currentConc) _concurrencyCombo.SelectedItem = item;
        }
        if (_concurrencyCombo.SelectedItem is null) _concurrencyCombo.SelectedIndex = 1;
        _concurrencyCombo.SelectionChanged += (_, _) =>
        {
            if (_isInitializing) return;
            if (_concurrencyCombo.SelectedItem is ComboBoxItem item && item.Tag is int c)
            {
                AppConfig.PlatformDownloadConcurrency = c;
                ShowFeedback($"已将第三方下载并发数设置为 {c} 线程，下次下载任务生效。");
            }
        };
        _root.Children.Add(_concurrencyCombo);

        int limitKb = AppConfig.SpeedLimitKBPerSecond;
        _root.Children.Add(new TextBlock
        {
            Text = limitKb > 0
                ? $"当前全局下载限速：{limitKb} KB/s（实时生效，可在 Starward「设置 → 下载设置」调整）"
                : "当前全局下载限速：不限速（可在 Starward「设置 → 下载设置」配置）",
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        _feedbackText = new TextBlock
        {
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        _root.Children.Add(_feedbackText);

        _isInitializing = false;
    }

    public void Refresh()
    {
        string? installPath = _getInstallPath();
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            _channelWarningBar.Visibility = Visibility.Collapsed;
            return;
        }
        var (channelName, isBilibili) = HypergryphPlatformProvider.DetectLocalChannel(installPath);
        if (isBilibili)
        {
            _channelText.Text = $"检测到当前目录为 {channelName}。Starward 仅拉取官服/国际服更新清单，请避免在此目录执行官服更新以免覆盖 B 服渠道配置。";
            _channelWarningBar.Visibility = Visibility.Visible;
        }
        else
        {
            _channelWarningBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowFeedback(string message)
    {
        _feedbackText.Text = message;
        _feedbackText.Visibility = Visibility.Visible;
    }

    private static Brush? GetThemeBrush(string key)
    {
        if (Application.Current?.Resources is ResourceDictionary res && res.TryGetValue(key, out object? val) && val is Brush brush)
        {
            return brush;
        }
        return null;
    }
}
