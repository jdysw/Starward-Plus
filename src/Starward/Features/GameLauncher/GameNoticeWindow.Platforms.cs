using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Starward.Core.HoYoPlay;
using System;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

public sealed partial class GameNoticeWindow
{
    private async Task InitializeThirdPartyNoticeWebViewAsync()
    {
        try
        {
            await webview.EnsureCoreWebView2Async();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Initialize WebView2 failed.");
            Close();
            return;
        }
        webview.CoreWebView2.ProcessFailed += (_, _) => Close();
        webview.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
        webview.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
        webview.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            webview.Visibility = Visibility.Visible;
            timer?.Stop();
        };
        await webview.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PlatformGameNoticeHelper.ReaderOverlayScript);
        await LoadThirdPartyNoticeBoardAsync(forceRefresh: false);
    }


    private async Task LoadThirdPartyNoticeBoardAsync(bool forceRefresh)
    {
        GameContent? content = null;
        if (CurrentGameId is not null)
        {
            try
            {
                content = await _gameNoticeService.GetThirdPartyGameContentAsync(CurrentGameId, forceRefresh);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Get third-party game notices ({GameBiz})", CurrentGameBiz);
            }
        }
        _gameNoticeService.MarkThirdPartyNoticeRead(CurrentGameBiz, content);
        bool isDark = (this.Content as FrameworkElement)?.ActualTheme != ElementTheme.Light;
        _cachedNoticeHtml = PlatformGameNoticeHelper.BuildNoticeBoardHtml(CurrentGameBiz, content, isDark);
        _isInReaderMode = false;
        webview.NavigateToString(_cachedNoticeHtml);
        webview.Visibility = Visibility.Visible;
        timer?.Stop();
    }
}
