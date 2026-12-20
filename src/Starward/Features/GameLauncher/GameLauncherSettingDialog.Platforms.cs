using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Display;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.Background;
using Starward.Features.GameInstall;
using Starward.Features.GameSelector;
using Starward.Features.GameSetting;
using Starward.GameInstall;
using Starward.GameInstall.HotUpdate;
using Starward.Helpers;
using Starward.Platforms;
using Starward.Platforms.Install;
using Starward.Platforms.Kuro;
using Starward.Platforms.Neverness;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System;

namespace Starward.Features.GameLauncher;

public sealed partial class GameLauncherSettingDialog
{
    private KuroResourcePackPanel? _kuroResourcePackPanel;
    private HypergryphSettingPanel? _hypergryphSettingPanel;

    private async Task InitializeKuroResourcePackPanelAsync()
    {
        try
        {
            if (_kuroResourcePackPanel is not null)
            {
                await _kuroResourcePackPanel.RefreshAsync(UnloadCancellationToken);
                return;
            }
            var registry = AppConfig.GetService<PlatformRegistry>();
            if (registry.ResolveByGameId(CurrentGameId) is not KuroPlatformProvider kuro)
            {
                return;
            }
            if (StackPanel_NevernessLoginMode.Parent is not StackPanel hostPanel)
            {
                return;
            }
            _kuroResourcePackPanel = new KuroResourcePackPanel(
                CurrentGameId,
                kuro,
                _gameInstallService,
                () => InstallPath,
                () => Hide(),
                () => GameSize = GetSize(InstallPath));
            hostPanel.Children.Add(_kuroResourcePackPanel.RootElement);
            await _kuroResourcePackPanel.RefreshAsync(UnloadCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "InitializeKuroResourcePackPanelAsync ({gameId})", CurrentGameId?.Id);
        }
    }

    private void InitializeHypergryphSettingPanel()
    {
        try
        {
            if (_hypergryphSettingPanel is not null)
            {
                _hypergryphSettingPanel.Refresh();
                return;
            }
            if (StackPanel_NevernessLoginMode.Parent is not StackPanel hostPanel)
            {
                return;
            }
            _hypergryphSettingPanel = new HypergryphSettingPanel(CurrentGameId, () => InstallPath);
            hostPanel.Children.Add(_hypergryphSettingPanel.RootElement);
            _hypergryphSettingPanel.Refresh();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "InitializeHypergryphSettingPanel ({gameId})", CurrentGameId?.Id);
        }
    }

    private async Task InitializePlatformSettingsAsync()
    {
        if (CurrentGameId == PlatformIds.NevernessCN)
        {
            StackPanel_NevernessLoginMode.Visibility = Visibility.Visible;
            NevernessLoginModeIndex = AppConfig.NevernessUseNativeLaunch ? 0 : 1;
            NevernessHasSavedSession = NevernessNativeGameHost.HasSavedSession;
        }
        if (CurrentGameId == PlatformIds.WuwaCN || CurrentGameId == PlatformIds.WuwaGlobal)
        {
            await InitializeKuroResourcePackPanelAsync();
        }
        if (CurrentGameId == PlatformIds.EndfieldCN || CurrentGameId == PlatformIds.EndfieldGlobal || CurrentGameId == PlatformIds.ArknightsCN)
        {
            InitializeHypergryphSettingPanel();
        }
    }

    /// <summary>
    /// 异环登录方式：0 = 原生登录（免官方启动器），1 = 调用官方启动器登录（NTEGame.exe）
    /// </summary>
    public int NevernessLoginModeIndex
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.NevernessUseNativeLaunch = value == 0;
            }
        }
    } = AppConfig.NevernessUseNativeLaunch ? 0 : 1;


    public bool NevernessHasSavedSession { get; set => SetProperty(ref field, value); }


    [RelayCommand]
    private void ClearNevernessSavedSession()
    {
        NevernessNativeGameHost.ClearSavedSession();
        NevernessHasSavedSession = NevernessNativeGameHost.HasSavedSession;
    }
}
