using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Starward.Platforms.DailyNote;
using Starward.Platforms.Gacha;
using System;
using System.Text.Json;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace Starward.Features.Gacha;

/// <summary>
/// Pure-C# themed WebView2 modal window for signing into official third-party publisher portals
/// (e.g., Hypergryph CN / Gryphline Global) and automatically capturing the official account token JSON.
/// </summary>
internal sealed class PlatformWebLoginWindow : WindowBase
{
    private readonly PlatformAccountDescriptor _descriptor;
    private readonly WebView2 _webView;
    private readonly TextBlock _statusText;
    private readonly Button _captureButton;
    private readonly ComboBox? _channelComboBox;
    private readonly TaskCompletionSource<(string TokenPayload, string Channel)?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _isProbing;
    private bool _autoProbeAttempted;
    private bool _completed;

    public nint ParentWindowHandle { get; set; }

    public PlatformWebLoginWindow(PlatformAccountDescriptor descriptor)
    {
        _descriptor = descriptor;

        var root = new Grid
        {
            RequestedTheme = ShouldAppsUseDarkMode() ? ElementTheme.Dark : ElementTheme.Light,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Custom title bar
        var titleBar = new Grid
        {
            Padding = new Thickness(16, 0, 140, 0),
        };
        titleBar.Children.Add(new TextBlock
        {
            Text = $"登录 {descriptor.DisplayName}",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        // Row 1: Action & status bar
        var toolbar = new Grid
        {
            Padding = new Thickness(16, 8, 16, 8),
            ColumnSpacing = 8,
        };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statusText = new TextBlock
        {
            Text = $"请在下方登录 {descriptor.DisplayName}，登录完成后点击右侧按钮（或等待自动获取）。",
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.85,
        };
        Grid.SetColumn(_statusText, 0);
        toolbar.Children.Add(_statusText);

        if (!string.IsNullOrWhiteSpace(descriptor.BilibiliTokenProbeUrl))
        {
            _channelComboBox = new ComboBox
            {
                ItemsSource = new[] { "官服", "B 服" },
                SelectedIndex = 0,
                MinWidth = 84,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(_channelComboBox, 1);
            toolbar.Children.Add(_channelComboBox);
        }

        _captureButton = new Button
        {
            Content = "已完成登录，立即同步",
            VerticalAlignment = VerticalAlignment.Center,
        };
        _captureButton.Click += CaptureButton_Click;
        Grid.SetColumn(_captureButton, 2);
        toolbar.Children.Add(_captureButton);

        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        // Row 2: WebView2
        _webView = new WebView2();
        Grid.SetRow(_webView, 2);
        root.Children.Add(_webView);

        Content = root;
        Title = $"登录 {descriptor.DisplayName}";

        try
        {
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            AdaptTitleBarButtonColorToActuallTheme();
            SetIcon();
        }
        catch { }

        Closed += PlatformWebLoginWindow_Closed;
        root.Loaded += Root_Loaded;
    }

    public async Task<(string TokenPayload, string Channel)?> LoginAsync()
    {
        try
        {
            if (ParentWindowHandle != nint.Zero)
            {
                User32.SetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_HWNDPARENT, ParentWindowHandle);
            }
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsModal = true;
            }
            CenterInScreen(620, 760);
            Activate();
            return await _tcs.Task;
        }
        finally
        {
            try
            {
                Close();
            }
            catch { }
        }
    }

    private void PlatformWebLoginWindow_Closed(object sender, WindowEventArgs args)
    {
        _completed = true;
        _tcs.TrySetResult(null);
    }

    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _webView.EnsureCoreWebView2Async();
            _webView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
            if (IsKuroBbs)
            {
                _webView.CoreWebView2.AddWebResourceRequestedFilter("*kurobbs.com*", CoreWebView2WebResourceContext.All);
                _webView.CoreWebView2.WebResourceRequested += CoreWebView2_WebResourceRequested;
            }
            _webView.CoreWebView2.Navigate(_descriptor.LoginUrl);
        }
        catch (Exception ex)
        {
            _statusText.Text = $"WebView2 初始化失败：{ex.Message}";
        }
    }

    private bool IsKuroBbs => string.Equals(_descriptor.PublisherKey, KuroDailyNoteProvider.PublisherKeyKuroCn, StringComparison.OrdinalIgnoreCase);

    private void CoreWebView2_WebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (_completed || !IsKuroBbs || !IsPublisherPage(args.Request.Uri) || !IsPublisherPage(sender.Source))
        {
            return;
        }
        try
        {
            if (args.Request.Headers.Contains("token"))
            {
                string token = args.Request.Headers.GetHeader("token");
                if (!string.IsNullOrWhiteSpace(token) && token.StartsWith("eyJ", StringComparison.Ordinal))
                {
                    _completed = true;
                    string payload = JsonSerializer.Serialize(new { token });
                    _tcs.TrySetResult((payload, "official"));
                }
            }
        }
        catch { }
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsKuroBbs)
        {
            await ProbeKuroTokenAsync();
            return;
        }
        NavigateToProbe();
    }

    private async Task ProbeKuroTokenAsync()
    {
        if (_webView.CoreWebView2 is null || _completed)
        {
            return;
        }
        if (!IsPublisherPage(_webView.CoreWebView2.Source))
        {
            _statusText.Text = "请返回库街区官方页面后再同步。";
            return;
        }
        _captureButton.IsEnabled = false;
        _statusText.Text = "正在检测库街区登录令牌...";
        try
        {
            const string js = """
                (() => {
                  const findJwt = (store) => {
                    if (!store) return '';
                    for (let i = 0; i < store.length; i++) {
                      const k = store.key(i);
                      const v = store.getItem(k) || '';
                      if (v.startsWith('eyJ') && v.split('.').length === 3) return v;
                      const m = v.match(/eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+/);
                      if (m) return m[0];
                    }
                    return '';
                  };
                  return findJwt(window.localStorage) || findJwt(window.sessionStorage) || '';
                })()
                """;
            string raw = await _webView.CoreWebView2.ExecuteScriptAsync(js);
            if (_completed || !IsPublisherPage(_webView.CoreWebView2.Source)) return;
            string token = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token))
            {
                var cookies = await _webView.CoreWebView2.CookieManager.GetCookiesAsync(_descriptor.LoginUrl);
                foreach (var c in cookies)
                {
                    if (!string.IsNullOrWhiteSpace(c.Value) && c.Value.StartsWith("eyJ", StringComparison.Ordinal))
                    {
                        token = c.Value;
                        break;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(token))
            {
                _completed = true;
                string payload = JsonSerializer.Serialize(new { token });
                _tcs.TrySetResult((payload, "official"));
                return;
            }
            _statusText.Text = "尚未检测到库街区登录状态，请先在下方完成登录后再点击同步。";
        }
        catch
        {
            _statusText.Text = "读取库街区令牌失败，请完成登录后重试。";
        }
        finally
        {
            if (!_completed)
            {
                _captureButton.IsEnabled = true;
            }
        }
    }

    private string CurrentChannel => _channelComboBox?.SelectedIndex == 1 ? "bilibili" : "official";

    private string CurrentProbeUrl =>
        _channelComboBox?.SelectedIndex == 1 && !string.IsNullOrWhiteSpace(_descriptor.BilibiliTokenProbeUrl)
            ? _descriptor.BilibiliTokenProbeUrl
            : _descriptor.OfficialTokenProbeUrl;

    private void NavigateToProbe()
    {
        if (_webView.CoreWebView2 is null || _completed)
        {
            return;
        }
        _isProbing = true;
        _captureButton.IsEnabled = false;
        _statusText.Text = "正在获取官方账号令牌...";
        _webView.CoreWebView2.Navigate(CurrentProbeUrl);
    }

    private bool IsPublisherPage(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost.Equals(_descriptor.Host, StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.EndsWith("." + _descriptor.Host, StringComparison.OrdinalIgnoreCase));

    private async void CoreWebView2_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_completed)
        {
            return;
        }

        string currentUrl = sender.Source ?? string.Empty;

        // Case 1: We navigated to the token probe endpoint -> read JSON body
        if (IsKuroBbs) return;
        if (_isProbing && (!args.IsSuccess || !IsPublisherPage(currentUrl) ||
            !string.Equals(currentUrl, CurrentProbeUrl, StringComparison.Ordinal)))
        {
            _isProbing = false;
            _captureButton.IsEnabled = true;
            _statusText.Text = "登录状态检查未完成，请登录后重新同步。";
            return;
        }
        if (_isProbing)
        {
            try
            {
                string jsResult = await sender.ExecuteScriptAsync("document.body ? document.body.innerText : ''");
                if (_completed || sender.Source != currentUrl || CurrentProbeUrl != currentUrl)
                {
                    _isProbing = false;
                    _captureButton.IsEnabled = true;
                    return;
                }
                string bodyText = JsonSerializer.Deserialize<string>(jsResult) ?? string.Empty;

                if (TryExtractValidTokenJson(bodyText, _descriptor.IsGlobal, out string normalizedPayload))
                {
                    _completed = true;
                    _tcs.TrySetResult((normalizedPayload, CurrentChannel));
                    return;
                }

                // Not logged in yet -> return to login page cleanly
                _isProbing = false;
                _captureButton.IsEnabled = true;
                _statusText.Text = "尚未检测到登录状态，请先在下方完成官方账号登录，再点击「已完成登录，立即同步」。";
                sender.Navigate(_descriptor.LoginUrl);
            }
            catch
            {
                _isProbing = false;
                _captureButton.IsEnabled = true;
                _statusText.Text = "读取令牌失败，请完成登录后重试。";
            }
            return;
        }

        // Case 2: User landed on post-login home page -> auto-probe once
        if (args.IsSuccess && IsPublisherPage(currentUrl) && !_autoProbeAttempted && IsLikelyLoggedInUrl(currentUrl))
        {
            _autoProbeAttempted = true;
            await Task.Delay(700);
            if (!_completed && !_isProbing)
            {
                NavigateToProbe();
            }
        }
    }

    private static bool IsLikelyLoggedInUrl(string url)
    {
        return url.Contains("/user/home", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/personal", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/accountInfo", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractValidTokenJson(string rawBody, bool isGlobal, out string normalizedPayload)
    {
        normalizedPayload = string.Empty;
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return false;
        }

        string trimmed = rawBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (!data.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            string? token = content.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(token) || token.Length < 16)
            {
                return false;
            }

            normalizedPayload = isGlobal
                ? JsonSerializer.Serialize(new { region = "global", data = new { content = token } })
                : JsonSerializer.Serialize(new { region = "cn", data = new { content = token } });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
