using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Starward.Platforms.Gacha;
using Starward.Platforms.GameRecord;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI;

namespace Starward.Features.GameRecord;

/// <summary>
/// Pure-C# WinUI 3 dashboard builder for third-party game records
/// (Arknights CN, Endfield CN/Global, Wuthering Waves CN).
/// Keeps GameRecordPage.xaml completely untouched to avoid upstream merge conflicts.
/// </summary>
internal static class PlatformGameRecordViewBuilder
{
    public static UIElement Build(
        PlatformAccountDescriptor descriptor,
        PlatformGameRecordOverview? overview,
        bool isLoading,
        string? errorMessage,
        string? checkInStatusMessage,
        bool isCheckingIn,
        bool supportsCheckIn,
        Func<Task> onRefreshAsync,
        Func<Task> onLoginAsync,
        Func<Task> onLogoutAsync,
        Func<Task> onCheckInAsync)
    {
        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(24, 20, 24, 32),
        };

        var root = new StackPanel
        {
            Spacing = 18,
            MaxWidth = 1120,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        scrollViewer.Content = root;

        if (isLoading && overview is null)
        {
            root.Children.Add(BuildLoadingState(descriptor));
            return scrollViewer;
        }

        if (overview is null)
        {
            root.Children.Add(BuildLoggedOutOrErrorState(descriptor, errorMessage, onLoginAsync, onRefreshAsync));
            return scrollViewer;
        }

        // 1. Header Card
        root.Children.Add(BuildHeaderCard(
            overview,
            isLoading,
            isCheckingIn,
            supportsCheckIn,
            onRefreshAsync,
            onLoginAsync,
            onLogoutAsync,
            onCheckInAsync));

        // Optional status / error banners
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            root.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Error,
                Title = "刷新失败",
                Message = errorMessage,
            });
        }

        if (!string.IsNullOrWhiteSpace(checkInStatusMessage))
        {
            root.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Informational,
                Title = "每日签到",
                Message = checkInStatusMessage,
            });
        }

        // 2. Summary KPI Cards
        if (overview.SummaryStats.Count > 0)
        {
            root.Children.Add(BuildStatsGrid(overview.SummaryStats, columns: 4));
        }

        // 3. Extra Sections (周期作战 / 基建 / 地区探索 / 逆境深塔与冥歌海墟等)
        foreach (var section in overview.ExtraSections)
        {
            if (section.Items.Count == 0)
            {
                continue;
            }
            root.Children.Add(BuildSectionCard(section));
        }

        // 4. Character / Operator Roster (searchable + rarity filterable)
        if (overview.Characters.Count > 0)
        {
            root.Children.Add(BuildCharacterRosterSection(overview.Characters));
        }

        // 5. Official Quick Tools / Links
        if (overview.QuickLinks.Count > 0)
        {
            root.Children.Add(BuildQuickLinksSection(overview.QuickLinks));
        }

        // 6. Footer timestamp
        root.Children.Add(new TextBlock
        {
            Text = $"数据更新于 {overview.UpdatedAt:yyyy-MM-dd HH:mm:ss}",
            FontSize = 12,
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Right,
        });

        return scrollViewer;
    }

    private static UIElement BuildLoadingState(PlatformAccountDescriptor descriptor)
    {
        var card = CreateCardBorder(new Thickness(28));
        var stack = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 32, 0, 32),
        };
        stack.Children.Add(new ProgressRing { Width = 36, Height = 36, IsActive = true });
        stack.Children.Add(new TextBlock
        {
            Text = $"正在从 {descriptor.DisplayName} 获取战绩总览...",
            FontSize = 14,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        card.Child = stack;
        return card;
    }

    private static UIElement BuildLoggedOutOrErrorState(
        PlatformAccountDescriptor descriptor,
        string? errorMessage,
        Func<Task> onLoginAsync,
        Func<Task> onRefreshAsync)
    {
        var card = CreateCardBorder(new Thickness(28));
        var stack = new StackPanel
        {
            Spacing = 14,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 20),
        };

        stack.Children.Add(new FontIcon
        {
            Glyph = "\uE9D2",
            FontSize = 36,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        stack.Children.Add(new TextBlock
        {
            Text = $"{descriptor.DisplayName} · 游戏战绩",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(errorMessage)
                ? $"登录 {descriptor.DisplayName} 后即可查看角色/干员图鉴、周期玩法进度、资源概览，并支持一键每日签到与官方工具直达。凭证与实时便笺及抽卡记录同步共享。"
                : errorMessage,
            FontSize = 13,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        });

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var loginBtn = new Button
        {
            Content = $"登录 {descriptor.DisplayName}",
            MinWidth = 140,
        };
        if (TryGetResource<Style>("AccentButtonStyle", out var accentStyle))
        {
            loginBtn.Style = accentStyle;
        }
        loginBtn.Click += async (_, _) => await onLoginAsync();
        btnRow.Children.Add(loginBtn);

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            var retryBtn = new Button
            {
                Content = "重试",
                MinWidth = 90,
            };
            retryBtn.Click += async (_, _) => await onRefreshAsync();
            btnRow.Children.Add(retryBtn);
        }

        stack.Children.Add(btnRow);
        card.Child = stack;
        return card;
    }

    private static UIElement BuildHeaderCard(
        PlatformGameRecordOverview overview,
        bool isLoading,
        bool isCheckingIn,
        bool supportsCheckIn,
        Func<Task> onRefreshAsync,
        Func<Task> onLoginAsync,
        Func<Task> onLogoutAsync,
        Func<Task> onCheckInAsync)
    {
        var card = CreateCardBorder(new Thickness(20, 16, 20, 16));
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Avatar
        var avatarBorder = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(28),
            Background = GetBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(40, 128, 128, 128)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(overview.AvatarUrl) && Uri.TryCreate(overview.AvatarUrl, UriKind.Absolute, out var avatarUri))
        {
            avatarBorder.Child = new Image
            {
                Source = new BitmapImage(avatarUri),
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            avatarBorder.Child = new FontIcon
            {
                Glyph = "\uE77B",
                FontSize = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        Grid.SetColumn(avatarBorder, 0);
        grid.Children.Add(avatarBorder);

        // Role Info
        var infoStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        nameRow.Children.Add(new TextBlock
        {
            Text = overview.RoleName,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (overview.Level > 0)
        {
            var levelBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Background = GetBrush("AccentFillColorDefaultBrush", Color.FromArgb(200, 0, 120, 212)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"Lv.{overview.Level}",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                },
            };
            nameRow.Children.Add(levelBadge);
        }
        infoStack.Children.Add(nameRow);

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(overview.ServerName))
        {
            metaParts.Add(overview.ServerName);
        }
        if (!string.IsNullOrWhiteSpace(overview.RoleId))
        {
            metaParts.Add($"UID: {overview.RoleId}");
        }
        if (!string.IsNullOrWhiteSpace(overview.MainProgress))
        {
            metaParts.Add(overview.MainProgress);
        }
        infoStack.Children.Add(new TextBlock
        {
            Text = string.Join("  ·  ", metaParts),
            FontSize = 13,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        // Action buttons
        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (supportsCheckIn)
        {
            var checkInBtn = CreateLabeledIconButton("\uE73E", isCheckingIn ? "签到中..." : "每日签到");
            checkInBtn.IsEnabled = !isCheckingIn && !isLoading;
            if (TryGetResource<Style>("AccentButtonStyle", out var accentStyle))
            {
                checkInBtn.Style = accentStyle;
            }
            checkInBtn.Click += async (_, _) => await onCheckInAsync();
            actionPanel.Children.Add(checkInBtn);
        }

        var refreshBtn = CreateLabeledIconButton("\uE72C", isLoading ? "刷新中..." : "刷新");
        refreshBtn.IsEnabled = !isLoading;
        refreshBtn.Click += async (_, _) => await onRefreshAsync();
        actionPanel.Children.Add(refreshBtn);

        var reloginBtn = CreateIconOnlyButton("\uE77B", "重新登录官方账号");
        reloginBtn.Click += async (_, _) => await onLoginAsync();
        actionPanel.Children.Add(reloginBtn);

        var logoutBtn = CreateIconOnlyButton("\uF3B1", "清除已保存凭证");
        logoutBtn.Click += async (_, _) => await onLogoutAsync();
        actionPanel.Children.Add(logoutBtn);

        Grid.SetColumn(actionPanel, 2);
        grid.Children.Add(actionPanel);

        card.Child = grid;
        return card;
    }

    private static UIElement BuildStatsGrid(List<PlatformGameRecordStat> stats, int columns)
    {
        int colCount = Math.Max(1, Math.Min(columns, stats.Count));
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        for (int c = 0; c < colCount; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        int rowCount = (stats.Count + colCount - 1) / colCount;
        for (int r = 0; r < rowCount; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < stats.Count; i++)
        {
            var stat = stats[i];
            var card = CreateCardBorder(new Thickness(16, 12, 16, 12));
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(new TextBlock
            {
                Text = stat.Label,
                FontSize = 12,
                Opacity = 0.68,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = stat.Value,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(stat.SubText))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = stat.SubText,
                    FontSize = 11,
                    Opacity = 0.65,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            card.Child = stack;
            Grid.SetRow(card, i / colCount);
            Grid.SetColumn(card, i % colCount);
            grid.Children.Add(card);
        }

        return grid;
    }

    private static UIElement BuildSectionCard(PlatformGameRecordSection section)
    {
        var card = CreateCardBorder(new Thickness(18, 14, 18, 16));
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new TextBlock
        {
            Text = section.Title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
        });
        stack.Children.Add(BuildStatsGrid(section.Items, columns: 3));
        card.Child = stack;
        return card;
    }

    private static UIElement BuildCharacterRosterSection(List<PlatformGameRecordCharacter> characters)
    {
        var card = CreateCardBorder(new Thickness(18, 14, 18, 18));
        var container = new StackPanel { Spacing = 12 };

        var headerGrid = new Grid { ColumnSpacing = 10 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var countTitle = new TextBlock
        {
            Text = $"角色 / 干员一览 ({characters.Count})",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(countTitle, 0);
        headerGrid.Children.Add(countTitle);

        var searchBox = new TextBox
        {
            PlaceholderText = "搜索名称 / 职业 / 武器...",
            Width = 200,
        };
        Grid.SetColumn(searchBox, 1);
        headerGrid.Children.Add(searchBox);

        var rarityCombo = new ComboBox { MinWidth = 108 };
        rarityCombo.Items.Add(new ComboBoxItem { Content = "全部星级", Tag = 0 });
        foreach (int rarity in characters.Select(c => c.Rarity).Where(r => r > 0).Distinct().OrderByDescending(r => r))
        {
            rarityCombo.Items.Add(new ComboBoxItem { Content = $"{rarity}★", Tag = rarity });
        }
        rarityCombo.SelectedIndex = 0;
        Grid.SetColumn(rarityCombo, 2);
        headerGrid.Children.Add(rarityCombo);

        container.Children.Add(headerGrid);

        var rosterHost = new Grid();
        container.Children.Add(rosterHost);

        void RenderFilteredRoster()
        {
            string keyword = (searchBox.Text ?? string.Empty).Trim();
            int selectedRarity = (rarityCombo.SelectedItem as ComboBoxItem)?.Tag is int r ? r : 0;

            var filtered = characters.Where(c =>
            {
                if (selectedRarity > 0 && c.Rarity != selectedRarity)
                {
                    return false;
                }
                if (!string.IsNullOrEmpty(keyword))
                {
                    bool hit = c.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (c.Profession?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (c.Element?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (c.WeaponInfo?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (c.SubInfo?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false);
                    if (!hit)
                    {
                        return false;
                    }
                }
                return true;
            }).ToList();

            countTitle.Text = filtered.Count == characters.Count
                ? $"角色 / 干员一览 ({characters.Count})"
                : $"角色 / 干员一览 ({filtered.Count} / {characters.Count})";

            rosterHost.Children.Clear();
            if (filtered.Count == 0)
            {
                rosterHost.Children.Add(new TextBlock
                {
                    Text = "没有匹配的角色或干员。",
                    FontSize = 13,
                    Opacity = 0.65,
                    Margin = new Thickness(0, 12, 0, 12),
                });
                return;
            }

            const int cols = 4;
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
            for (int c = 0; c < cols; c++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            int rows = (filtered.Count + cols - 1) / cols;
            for (int row = 0; row < rows; row++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (int i = 0; i < filtered.Count; i++)
            {
                var ch = filtered[i];
                var itemCard = BuildCharacterCard(ch);
                Grid.SetRow(itemCard, i / cols);
                Grid.SetColumn(itemCard, i % cols);
                grid.Children.Add(itemCard);
            }

            rosterHost.Children.Add(grid);
        }

        searchBox.TextChanged += (_, _) => RenderFilteredRoster();
        rarityCombo.SelectionChanged += (_, _) => RenderFilteredRoster();
        RenderFilteredRoster();

        card.Child = container;
        return card;
    }

    private static Border BuildCharacterCard(PlatformGameRecordCharacter ch)
    {
        Color rarityColor = ch.Rarity switch
        {
            >= 6 => Color.FromArgb(255, 232, 152, 42),
            5 => Color.FromArgb(255, 206, 155, 62),
            4 => Color.FromArgb(255, 138, 108, 214),
            3 => Color.FromArgb(255, 72, 148, 218),
            _ => Color.FromArgb(255, 128, 128, 128),
        };

        var outer = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128)),
            Background = GetBrush("LayerFillColorDefaultBrush", Color.FromArgb(22, 128, 128, 128)),
            Padding = new Thickness(10, 8, 10, 8),
        };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left avatar or rarity strip
        if (!string.IsNullOrWhiteSpace(ch.AvatarUrl) && Uri.TryCreate(ch.AvatarUrl, UriKind.Absolute, out var uri))
        {
            var avatar = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0, 0, 0, 2.5),
                BorderBrush = new SolidColorBrush(rarityColor),
                Background = GetBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(30, 128, 128, 128)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Image
                {
                    Source = new BitmapImage(uri),
                    Stretch = Stretch.UniformToFill,
                },
            };
            Grid.SetColumn(avatar, 0);
            grid.Children.Add(avatar);
        }
        else
        {
            var bar = new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(rarityColor),
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);
        }

        // Right details
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBlock = new TextBlock
        {
            Text = ch.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(nameBlock, 0);
        topRow.Children.Add(nameBlock);

        string badgeText = ch.Level > 0 ? $"Lv.{ch.Level}" : (ch.Rarity > 0 ? $"{ch.Rarity}★" : string.Empty);
        if (!string.IsNullOrEmpty(badgeText))
        {
            var lvBlock = new TextBlock
            {
                Text = badgeText,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(rarityColor),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(lvBlock, 1);
            topRow.Children.Add(lvBlock);
        }
        stack.Children.Add(topRow);

        var subParts = new List<string>();
        if (ch.Rarity > 0)
        {
            subParts.Add($"{ch.Rarity}★");
        }
        if (!string.IsNullOrWhiteSpace(ch.Profession))
        {
            subParts.Add(ch.Profession);
        }
        if (!string.IsNullOrWhiteSpace(ch.Element))
        {
            subParts.Add(ch.Element);
        }
        if (!string.IsNullOrWhiteSpace(ch.SubInfo))
        {
            subParts.Add(ch.SubInfo);
        }
        if (subParts.Count > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", subParts),
                FontSize = 11,
                Opacity = 0.72,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        if (!string.IsNullOrWhiteSpace(ch.WeaponInfo))
        {
            stack.Children.Add(new TextBlock
            {
                Text = ch.WeaponInfo,
                FontSize = 11,
                Opacity = 0.62,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        outer.Child = grid;
        return outer;
    }

    private static UIElement BuildQuickLinksSection(List<PlatformQuickLink> links)
    {
        var card = CreateCardBorder(new Thickness(18, 14, 18, 16));
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new TextBlock
        {
            Text = "官方工具与入口",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
        });

        int cols = Math.Min(3, links.Count);
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        for (int c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        int rows = (links.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            var btnContent = new Grid { ColumnSpacing = 10 };
            btnContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(new TextBlock
            {
                Text = link.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(link.Description))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = link.Description,
                    FontSize = 11,
                    Opacity = 0.68,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(textStack, 0);
            btnContent.Children.Add(textStack);

            var extIcon = new FontIcon
            {
                Glyph = "\uE8A7",
                FontSize = 13,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(extIcon, 1);
            btnContent.Children.Add(extIcon);

            var btn = new Button
            {
                Content = btnContent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10),
            };
            string targetUrl = link.Url;
            btn.Click += async (_, _) =>
            {
                if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
                {
                    await Launcher.LaunchUriAsync(uri);
                }
            };
            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            grid.Children.Add(btn);
        }

        stack.Children.Add(grid);
        card.Child = stack;
        return card;
    }

    private static Border CreateCardBorder(Thickness padding)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128)),
            Background = GetBrush("CardBackgroundFillColorDefaultBrush", Color.FromArgb(24, 128, 128, 128)),
            Padding = padding,
        };
    }

    private static Button CreateLabeledIconButton(string glyph, string label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = label, FontSize = 13 });
        return new Button
        {
            Content = panel,
            Padding = new Thickness(12, 6, 12, 6),
        };
    }

    private static Button CreateIconOnlyButton(string glyph, string tooltip)
    {
        var btn = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Padding = new Thickness(9, 7, 9, 7),
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static Brush GetBrush(string key, Color fallback)
    {
        if (TryGetResource<Brush>(key, out var brush) && brush is not null)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }

    private static bool TryGetResource<T>(string key, out T? value) where T : class
    {
        if (Application.Current?.Resources is not null && Application.Current.Resources.TryGetValue(key, out object? raw) && raw is T typed)
        {
            value = typed;
            return true;
        }
        value = null;
        return false;
    }
}
