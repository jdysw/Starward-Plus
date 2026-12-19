using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Core;
using Starward.Features.Gacha;
using Starward.Helpers;
using Starward.Platforms.DailyNote;
using System;
using System.Threading.Tasks;

namespace Starward.Features.GameRecord.DailyNote;

public sealed partial class DailyNoteButton
{
    private readonly PlatformDailyNoteRegistry _platformDailyNoteRegistry = AppConfig.GetService<PlatformDailyNoteRegistry>();

    private PlatformDailyNoteData? _platformDailyNote;

    private bool _isPlatformLoading;

    private bool _isPlatformCheckingIn;

    private string? _platformCheckInMessage;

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
}
