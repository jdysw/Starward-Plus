using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core;
using Starward.Core.GameRecord;
using Starward.Features.Gacha;
using Starward.Helpers;
using Starward.Platforms.DailyNote;
using Starward.Platforms.GameRecord;
using System;
using System.Threading.Tasks;

namespace Starward.Features.GameRecord;

public sealed partial class GameRecordPage
{
    private readonly PlatformGameRecordRegistry _platformGameRecordRegistry = AppConfig.GetService<PlatformGameRecordRegistry>();

    private readonly PlatformDailyNoteRegistry _platformDailyNoteRegistry = AppConfig.GetService<PlatformDailyNoteRegistry>();

    private PlatformGameRecordOverview? _platformOverview;
    private bool _isPlatformLoading;
    private string? _platformError;
    private string? _platformCheckInMessage;
    private bool _isPlatformCheckingIn;
    private NavigationViewItem? _platformOverviewNavItem;

    private bool IsThirdPartyGameRecord => _platformGameRecordRegistry.Supports(CurrentGameBiz);

    #region Third-Party Game Record


    private async Task LoadThirdPartyGameRecordAsync()
    {
        var provider = _platformGameRecordRegistry.GetProvider(CurrentGameBiz);
        if (provider is null)
        {
            return;
        }

        var descriptor = provider.GetLoginAccount(CurrentGameBiz);
        string? savedToken = PlatformAccountStore.GetToken(descriptor.PublisherKey);
        if (string.IsNullOrWhiteSpace(savedToken))
        {
            _platformOverview = null;
            _platformError = null;
            _isPlatformLoading = false;
            CurrentRole = null;
            GameRoleList = [];
            RenderThirdPartyGameRecordView();
            return;
        }

        _isPlatformLoading = true;
        _platformError = null;
        RenderThirdPartyGameRecordView();

        try
        {
            var overview = await provider.GetOverviewAsync(CurrentGameBiz, savedToken, UnloadCancellationToken);
            _platformOverview = overview;
            _platformError = null;
            var role = new GameRecordRole
            {
                GameBiz = CurrentGameBiz,
                Uid = long.TryParse(overview.RoleId, out long uid) ? uid : 0,
                Nickname = overview.RoleName,
                Region = overview.ServerId,
                RegionName = overview.ServerName,
                Level = overview.Level,
                HeadIcon = overview.AvatarUrl ?? string.Empty,
            };
            CurrentRole = role;
            GameRoleList = [role];
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _platformError = ex.Message;
            _logger.LogWarning(ex, "Load third-party game record failed ({GameBiz}).", CurrentGameBiz);
        }
        finally
        {
            _isPlatformLoading = false;
            RenderThirdPartyGameRecordView();
        }
    }


    private async Task LoginThirdPartyAccountAsync()
    {
        var provider = _platformGameRecordRegistry.GetProvider(CurrentGameBiz);
        if (provider is null)
        {
            return;
        }

        try
        {
            var descriptor = provider.GetLoginAccount(CurrentGameBiz);
            var loginWindow = new PlatformWebLoginWindow(descriptor)
            {
                ParentWindowHandle = XamlRoot?.GetWindowHandle() ?? nint.Zero,
            };
            var result = await loginWindow.LoginAsync();
            if (result is not null)
            {
                PlatformAccountStore.SaveToken(descriptor.PublisherKey, result.Value.Channel, result.Value.TokenPayload);
                _platformCheckInMessage = null;
                await LoadThirdPartyGameRecordAsync();
            }
        }
        catch (Exception ex)
        {
            _platformError = ex.Message;
            _logger.LogError(ex, "Third-party game record login failed ({GameBiz}).", CurrentGameBiz);
            RenderThirdPartyGameRecordView();
        }
    }


    private Task LogoutThirdPartyAccountAsync()
    {
        var provider = _platformGameRecordRegistry.GetProvider(CurrentGameBiz);
        if (provider is not null)
        {
            var descriptor = provider.GetLoginAccount(CurrentGameBiz);
            PlatformAccountStore.DeleteToken(descriptor.PublisherKey);
        }
        _platformOverview = null;
        _platformError = null;
        _platformCheckInMessage = null;
        CurrentRole = null;
        GameRoleList = [];
        RenderThirdPartyGameRecordView();
        return Task.CompletedTask;
    }


    private async Task ExecuteThirdPartyCheckInAsync()
    {
        var dailyProvider = _platformDailyNoteRegistry.GetProvider(CurrentGameBiz);
        if (dailyProvider is null)
        {
            return;
        }
        var descriptor = dailyProvider.GetLoginAccount(CurrentGameBiz);
        string? savedToken = PlatformAccountStore.GetToken(descriptor.PublisherKey);
        if (string.IsNullOrWhiteSpace(savedToken))
        {
            await LoginThirdPartyAccountAsync();
            return;
        }

        _isPlatformCheckingIn = true;
        _platformCheckInMessage = null;
        RenderThirdPartyGameRecordView();
        try
        {
            var res = await dailyProvider.CheckInAsync(CurrentGameBiz, savedToken, cachedNote: null, cancellationToken: UnloadCancellationToken);
            _platformCheckInMessage = res.Message;
        }
        catch (Exception ex)
        {
            _platformCheckInMessage = $"签到失败：{ex.Message}";
            _logger.LogWarning(ex, "Third-party check-in from GameRecordPage failed ({GameBiz}).", CurrentGameBiz);
        }
        finally
        {
            _isPlatformCheckingIn = false;
            RenderThirdPartyGameRecordView();
        }
    }


    private void RenderThirdPartyGameRecordView()
    {
        var provider = _platformGameRecordRegistry.GetProvider(CurrentGameBiz);
        if (provider is null)
        {
            return;
        }
        var descriptor = provider.GetLoginAccount(CurrentGameBiz);
        bool supportsCheckIn = _platformDailyNoteRegistry.Supports(CurrentGameBiz);
        frame.Content = PlatformGameRecordViewBuilder.Build(
            descriptor,
            _platformOverview,
            _isPlatformLoading,
            _platformError,
            _platformCheckInMessage,
            _isPlatformCheckingIn,
            supportsCheckIn,
            onRefreshAsync: LoadThirdPartyGameRecordAsync,
            onLoginAsync: LoginThirdPartyAccountAsync,
            onLogoutAsync: LogoutThirdPartyAccountAsync,
            onCheckInAsync: ExecuteThirdPartyCheckInAsync);
    }


    #endregion
}
