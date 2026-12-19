using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Starward.Platforms;
using Starward.Platforms.Neverness;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

public sealed partial class GameLauncherSettingDialog
{
    private Task InitializePlatformSettingsAsync()
    {
        if (CurrentGameId == PlatformIds.NevernessCN)
        {
            StackPanel_NevernessLoginMode.Visibility = Visibility.Visible;
            NevernessLoginModeIndex = AppConfig.NevernessUseNativeLaunch ? 0 : 1;
            NevernessHasSavedSession = NevernessNativeGameHost.HasSavedSession;
        }
        return Task.CompletedTask;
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
