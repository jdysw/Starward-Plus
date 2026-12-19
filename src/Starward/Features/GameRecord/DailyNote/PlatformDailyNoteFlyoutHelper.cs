using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Starward.Platforms.DailyNote;
using Starward.Platforms.Gacha;
using System;
using System.Threading.Tasks;

namespace Starward.Features.GameRecord.DailyNote;

/// <summary>
/// Pure-C# WinUI 3 Flyout builder for third-party game Daily Notes (Arknights, Endfield, Wuthering Waves).
/// Keeps DailyNoteButton.xaml completely untouched to avoid upstream merge conflicts.
/// </summary>
internal static class PlatformDailyNoteFlyoutHelper
{
    public static UIElement CreateButtonIcon()
    {
        return new FontIcon
        {
            Glyph = "\uE945",
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    public static Flyout CreateFlyout(
        PlatformAccountDescriptor descriptor,
        PlatformDailyNoteData? data,
        bool isLoading,
        string? errorMessage,
        string? checkInStatusMessage,
        bool isCheckingIn,
        Func<Task> onRefreshAsync,
        Func<Task> onLoginAsync,
        Func<Task> onLogoutAsync,
        Func<Task> onCheckInAsync)
    {
        var root = new StackPanel
        {
            MinWidth = 280,
            MaxWidth = 340,
            Spacing = 10,
        };

        // Top header row
        var headerGrid = new Grid { ColumnSpacing = 8 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = data is not null ? data.RoleName : descriptor.DisplayName,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        string subtitle = data is not null
            ? $"{data.ServerName}  {data.LevelText}".Trim()
            : "实时便笺与每日签到";
        titleStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        var refreshBtn = CreateIconButton("\uE72C", "刷新实时便笺");
        refreshBtn.IsEnabled = !isLoading;
        refreshBtn.Click += async (_, _) => await onRefreshAsync();
        Grid.SetColumn(refreshBtn, 1);
        headerGrid.Children.Add(refreshBtn);

        var accountBtn = CreateIconButton(data is not null ? "\uE77B" : "\uE8D7", data is not null ? "重新登录官方账号" : "登录官方账号");
        accountBtn.Click += async (_, _) => await onLoginAsync();
        Grid.SetColumn(accountBtn, 2);
        headerGrid.Children.Add(accountBtn);

        root.Children.Add(headerGrid);
        root.Children.Add(new MenuFlyoutSeparator());

        if (isLoading && data is null)
        {
            var loadingPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 10,
                Margin = new Thickness(0, 12, 0, 12),
            };
            loadingPanel.Children.Add(new ProgressRing { Width = 20, Height = 20, IsActive = true });
            loadingPanel.Children.Add(new TextBlock
            {
                Text = "正在获取实时便笺...",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Opacity = 0.85,
            });
            root.Children.Add(loadingPanel);
        }
        else if (data is null && string.IsNullOrWhiteSpace(errorMessage))
        {
            root.Children.Add(new TextBlock
            {
                Text = $"登录 {descriptor.DisplayName} 后即可查看体力/理智恢复、日常进度，并支持一键每日签到。",
                FontSize = 12,
                Opacity = 0.8,
                TextWrapping = TextWrapping.Wrap,
            });
            var loginBtn = new Button
            {
                Content = $"登录 {descriptor.DisplayName}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            loginBtn.Click += async (_, _) => await onLoginAsync();
            root.Children.Add(loginBtn);
        }
        else
        {
            if (data is not null)
            {
                // Primary Stamina / Sanity section
                var staminaHeader = new Grid();
                staminaHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                staminaHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                staminaHeader.Children.Add(new TextBlock
                {
                    Text = data.StaminaName,
                    FontSize = 13,
                    Opacity = 0.8,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                var staminaVal = new TextBlock
                {
                    Text = $"{data.CurrentStamina} / {data.MaxStamina}",
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(staminaVal, 1);
                staminaHeader.Children.Add(staminaVal);
                root.Children.Add(staminaHeader);

                root.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = Math.Max(1, data.MaxStamina),
                    Value = Math.Clamp(data.CurrentStamina, 0, Math.Max(1, data.MaxStamina)),
                });

                if (!string.IsNullOrWhiteSpace(data.StaminaSubText))
                {
                    root.Children.Add(new TextBlock
                    {
                        Text = data.StaminaSubText,
                        FontSize = 12,
                        Opacity = 0.72,
                    });
                }

                // Metrics list
                if (data.Metrics.Count > 0)
                {
                    root.Children.Add(new MenuFlyoutSeparator());
                    var metricsStack = new StackPanel { Spacing = 6 };
                    foreach (var m in data.Metrics)
                    {
                        var row = new Grid { ColumnSpacing = 12 };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        row.Children.Add(new TextBlock
                        {
                            Text = m.Label,
                            FontSize = 13,
                            Opacity = 0.8,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });

                        var valText = new TextBlock
                        {
                            Text = m.Value,
                            FontSize = 13,
                            FontWeight = m.IsHighlight ? FontWeights.SemiBold : FontWeights.Normal,
                        };
                        Grid.SetColumn(valText, 1);
                        row.Children.Add(valText);
                        metricsStack.Children.Add(row);
                    }
                    root.Children.Add(metricsStack);
                }

                // Check-in & footer bar
                if (data.SupportsCheckIn)
                {
                    root.Children.Add(new MenuFlyoutSeparator());
                    var actionGrid = new Grid { ColumnSpacing = 8 };
                    actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    bool alreadySigned = data.HasCheckedInToday == true;
                    var signBtn = new Button
                    {
                        Content = isCheckingIn ? "正在签到..." : (alreadySigned ? "今日已签到" : "每日签到"),
                        IsEnabled = !isCheckingIn && !alreadySigned,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    };
                    signBtn.Click += async (_, _) => await onCheckInAsync();
                    Grid.SetColumn(signBtn, 0);
                    actionGrid.Children.Add(signBtn);

                    var logoutBtn = CreateIconButton("\uF3B1", "退出并清除本地登录凭证");
                    logoutBtn.Click += async (_, _) => await onLogoutAsync();
                    Grid.SetColumn(logoutBtn, 1);
                    actionGrid.Children.Add(logoutBtn);

                    root.Children.Add(actionGrid);
                }

                if (!string.IsNullOrWhiteSpace(checkInStatusMessage))
                {
                    root.Children.Add(new TextBlock
                    {
                        Text = checkInStatusMessage,
                        FontSize = 12,
                        Opacity = 0.85,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }

                root.Children.Add(new TextBlock
                {
                    Text = $"更新于 {data.UpdatedAt:HH:mm:ss}",
                    FontSize = 11,
                    Opacity = 0.55,
                    HorizontalAlignment = HorizontalAlignment.Right,
                });
            }

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                root.Children.Add(new TextBlock
                {
                    Text = errorMessage,
                    FontSize = 12,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                });
                var retryRow = new Grid { ColumnSpacing = 8 };
                retryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                retryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var retryBtn = new Button { Content = "重试", HorizontalAlignment = HorizontalAlignment.Stretch };
                retryBtn.Click += async (_, _) => await onRefreshAsync();
                Grid.SetColumn(retryBtn, 0);
                retryRow.Children.Add(retryBtn);

                var reloginBtn = new Button { Content = "重新登录", HorizontalAlignment = HorizontalAlignment.Stretch };
                reloginBtn.Click += async (_, _) => await onLoginAsync();
                Grid.SetColumn(reloginBtn, 1);
                retryRow.Children.Add(reloginBtn);

                root.Children.Add(retryRow);
            }
        }

        return new Flyout
        {
            Placement = FlyoutPlacementMode.LeftEdgeAlignedTop,
            Content = root,
        };
    }

    private static Button CreateIconButton(string glyph, string tooltip)
    {
        var btn = new Button
        {
            Padding = new Thickness(6),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Content = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
            },
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }
}
