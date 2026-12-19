using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core;
using Starward.Core.GameRecord;
using Starward.Core.GameRecord.BH3.DailyNote;
using Starward.Core.GameRecord.Genshin.DailyNote;
using Starward.Core.GameRecord.StarRail.DailyNote;
using Starward.Core.GameRecord.ZZZ.DailyNote;
using Starward.Core.HoYoPlay;
using Starward.Features.Gacha;
using Starward.Features.GameRecord.BH3;
using Starward.Features.GameRecord.Genshin;
using Starward.Features.GameRecord.StarRail;
using Starward.Features.GameRecord.ZZZ;
using Starward.Helpers;
using Starward.Platforms.DailyNote;
using System;
using System.Threading.Tasks;


namespace Starward.Features.GameRecord.DailyNote;

[INotifyPropertyChanged]
public sealed partial class DailyNoteButton : UserControl
{

    private readonly ILogger<DailyNoteButton> _logger = AppConfig.GetLogger<DailyNoteButton>();


    private readonly GameRecordBH3Service _gameRecordBH3Service = AppConfig.GetService<GameRecordBH3Service>();

    private readonly GameRecordGenshinService _gameRecordGenshinService = AppConfig.GetService<GameRecordGenshinService>();

    private readonly GameRecordStarRailService _gameRecordStarRailService = AppConfig.GetService<GameRecordStarRailService>();

    private readonly GameRecordZZZService _gameRecordZZZService = AppConfig.GetService<GameRecordZZZService>();

    private readonly GameRecordRoleService _gameRecordRoleService = AppConfig.GetService<GameRecordRoleService>();

    private readonly PlatformDailyNoteRegistry _platformDailyNoteRegistry = AppConfig.GetService<PlatformDailyNoteRegistry>();

    private PlatformDailyNoteData? _platformDailyNote;

    private bool _isPlatformLoading;

    private bool _isPlatformCheckingIn;

    private string? _platformCheckInMessage;


    public DailyNoteButton()
    {
        this.InitializeComponent();
        this.Visibility = Visibility.Collapsed;
    }



    public GameId CurrentGameId
    {
        get; set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsBH3Enabled));
                OnPropertyChanged(nameof(IsGenshinEnabled));
                OnPropertyChanged(nameof(IsStarRailEnabled));
                OnPropertyChanged(nameof(IsZZZEnabled));
            }
        }
    }



    public bool IsBH3Enabled => CurrentGameId?.GameBiz.Game is GameBiz.bh3;

    public bool IsGenshinEnabled => CurrentGameId?.GameBiz.Game is GameBiz.hk4e;

    public bool IsStarRailEnabled => CurrentGameId?.GameBiz.Game is GameBiz.hkrpg;

    public bool IsZZZEnabled => CurrentGameId?.GameBiz.Game is GameBiz.nap;



    private GameRecordRole? GameRecordRole { get; set => SetProperty(ref field, value); }


    public BH3DailyNote BH3DailyNote { get; set => SetProperty(ref field, value); }

    public GenshinDailyNote GenshinDailyNote { get; set => SetProperty(ref field, value); }

    public StarRailDailyNote StarRailDailyNote { get; set => SetProperty(ref field, value); }

    public ZZZDailyNote ZZZDailyNote { get; set => SetProperty(ref field, value); }


    public string? ErrorMessage { get; set => SetProperty(ref field, value); }



    private void Button_DailyNote_Loaded(object sender, RoutedEventArgs e)
    {
        if (CurrentGameId is null)
        {
            return;
        }
        if (!GameFeatureConfig.FromGameId(CurrentGameId).SupportDailyNote)
        {
            return;
        }
        RefreshDailyNoteCommand.Execute(false);
    }



    private void Button_DailyNote_Unloaded(object sender, RoutedEventArgs e)
    {
        GameRecordRole = null;
        BH3DailyNote = null!;
        GenshinDailyNote = null!;
        StarRailDailyNote = null!;
        ZZZDailyNote = null!;
        _platformDailyNote = null;
        _platformCheckInMessage = null;
    }



    [RelayCommand]
    private async Task RefreshDailyNoteAsync(bool? forceUpdate)
    {
        try
        {
            if (!forceUpdate.HasValue)
            {
                forceUpdate = true;
            }
            GameBiz gameBiz = CurrentGameId.GameBiz;
            var thirdPartyProvider = _platformDailyNoteRegistry.GetProvider(gameBiz);
            if (thirdPartyProvider is not null)
            {
                await RefreshThirdPartyDailyNoteAsync(thirdPartyProvider, gameBiz);
                return;
            }
            GameRecordRole = GameRecordRoleService.GetLastSelectGameRecordRoleOrTheFirstOne(gameBiz);
            if (GameRecordRole is not null)
            {
                GameRecordRole role = GameRecordRole;
                this.Visibility = Visibility.Visible;
                ErrorMessage = null;
                if (IsBH3Enabled)
                {
                    BH3DailyNote = await GetDailyNoteWithRetryAsync(role, () => _gameRecordBH3Service.GetBH3DailyNoteAsync(role, forceUpdate.Value));
                }
                if (IsGenshinEnabled)
                {
                    GenshinDailyNote = await GetDailyNoteWithRetryAsync(role, () => _gameRecordGenshinService.GetGenshinDailyNoteAsync(role, forceUpdate.Value));
                }
                if (IsStarRailEnabled)
                {
                    StarRailDailyNote = await GetDailyNoteWithRetryAsync(role, () => _gameRecordStarRailService.GetStarRailDailyNoteAsync(role, forceUpdate.Value));
                }
                if (IsZZZEnabled)
                {
                    ZZZDailyNote = await GetDailyNoteWithRetryAsync(role, () => _gameRecordZZZService.GetZZZDailyNoteAsync(role, forceUpdate.Value));
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is miHoYoApiException)
            {
                ErrorMessage = $"Error Code: {ex.Message}";
            }
            _logger.LogError(ex, "Refresh daily note failed (Biz: {GameBiz}, Server: {GameServer}, Uid: {Uid})", CurrentGameId?.GameBiz, GameRecordRole?.Region, GameRecordRole?.Uid);
        }
    }


    private async Task RefreshThirdPartyDailyNoteAsync(IPlatformDailyNoteProvider provider, GameBiz gameBiz)
    {
        this.Visibility = Visibility.Visible;
        Button_DailyNote.Content = PlatformDailyNoteFlyoutHelper.CreateButtonIcon();
        ToolTipService.SetToolTip(Button_DailyNote, "实时便笺与每日签到");

        var descriptor = provider.GetLoginAccount(gameBiz);
        string? savedToken = PlatformAccountStore.GetToken(descriptor.PublisherKey);
        if (string.IsNullOrWhiteSpace(savedToken))
        {
            _platformDailyNote = null;
            ErrorMessage = null;
            _isPlatformLoading = false;
            RebuildThirdPartyFlyout(provider, gameBiz);
            return;
        }

        _isPlatformLoading = true;
        ErrorMessage = null;
        RebuildThirdPartyFlyout(provider, gameBiz);
        try
        {
            _platformDailyNote = await provider.GetDailyNoteAsync(gameBiz, savedToken);
            ErrorMessage = null;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _logger.LogWarning(ex, "Refresh third-party daily note failed ({GameBiz})", gameBiz);
        }
        finally
        {
            _isPlatformLoading = false;
            RebuildThirdPartyFlyout(provider, gameBiz);
        }
    }


    private void RebuildThirdPartyFlyout(IPlatformDailyNoteProvider provider, GameBiz gameBiz)
    {
        var descriptor = provider.GetLoginAccount(gameBiz);
        Button_DailyNote.Flyout = PlatformDailyNoteFlyoutHelper.CreateFlyout(
            descriptor,
            _platformDailyNote,
            _isPlatformLoading,
            ErrorMessage,
            _platformCheckInMessage,
            _isPlatformCheckingIn,
            onRefreshAsync: () => RefreshThirdPartyDailyNoteAsync(provider, gameBiz),
            onLoginAsync: () => LoginThirdPartyAccountAsync(provider, gameBiz),
            onLogoutAsync: () => LogoutThirdPartyAccountAsync(provider, gameBiz),
            onCheckInAsync: () => ExecuteThirdPartyCheckInAsync(provider, gameBiz));
    }


    private async Task LoginThirdPartyAccountAsync(IPlatformDailyNoteProvider provider, GameBiz gameBiz)
    {
        try
        {
            Button_DailyNote.Flyout?.Hide();
            var descriptor = provider.GetLoginAccount(gameBiz);
            var loginWindow = new PlatformWebLoginWindow(descriptor)
            {
                ParentWindowHandle = XamlRoot?.GetWindowHandle() ?? nint.Zero,
            };
            var result = await loginWindow.LoginAsync();
            if (result is not null)
            {
                PlatformAccountStore.SaveToken(descriptor.PublisherKey, result.Value.Channel, result.Value.TokenPayload);
                _platformCheckInMessage = null;
                await RefreshThirdPartyDailyNoteAsync(provider, gameBiz);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _logger.LogError(ex, "Third-party daily note login failed ({GameBiz})", gameBiz);
            RebuildThirdPartyFlyout(provider, gameBiz);
        }
    }


    private Task LogoutThirdPartyAccountAsync(IPlatformDailyNoteProvider provider, GameBiz gameBiz)
    {
        var descriptor = provider.GetLoginAccount(gameBiz);
        PlatformAccountStore.DeleteToken(descriptor.PublisherKey);
        _platformDailyNote = null;
        _platformCheckInMessage = null;
        ErrorMessage = null;
        RebuildThirdPartyFlyout(provider, gameBiz);
        return Task.CompletedTask;
    }


    private async Task ExecuteThirdPartyCheckInAsync(IPlatformDailyNoteProvider provider, GameBiz gameBiz)
    {
        var descriptor = provider.GetLoginAccount(gameBiz);
        string? savedToken = PlatformAccountStore.GetToken(descriptor.PublisherKey);
        if (string.IsNullOrWhiteSpace(savedToken))
        {
            await LoginThirdPartyAccountAsync(provider, gameBiz);
            return;
        }
        _isPlatformCheckingIn = true;
        _platformCheckInMessage = null;
        RebuildThirdPartyFlyout(provider, gameBiz);
        try
        {
            var result = await provider.CheckInAsync(gameBiz, savedToken, _platformDailyNote);
            _platformCheckInMessage = result.Message;
            if (result.Success && _platformDailyNote is not null)
            {
                _platformDailyNote.HasCheckedInToday = true;
            }
        }
        catch (Exception ex)
        {
            _platformCheckInMessage = $"签到失败：{ex.Message}";
            _logger.LogWarning(ex, "Third-party daily check-in failed ({GameBiz})", gameBiz);
        }
        finally
        {
            _isPlatformCheckingIn = false;
            RebuildThirdPartyFlyout(provider, gameBiz);
        }
    }





    /// <summary>
    /// 获取每日便笺，登录失效时通过关联的通行证账号刷新 Cookie 后重试
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="role"></param>
    /// <param name="getDailyNote"></param>
    /// <returns></returns>
    private async Task<T> GetDailyNoteWithRetryAsync<T>(GameRecordRole role, Func<Task<T>> getDailyNote)
    {
        try
        {
            return await getDailyNote();
        }
        catch (miHoYoApiException ex) when (ex.ReturnCode is -100 or 10001)
        {
            await _gameRecordRoleService.UpdateGameRoleAsync(role);
            return await getDailyNote();
        }
    }




    public static string ZZZMemberCardRemainingDaysToString(int remainingDays)
    {
        return string.Format(Lang.DailyNoteButton_0DaySRemaining, remainingDays);
    }





}
