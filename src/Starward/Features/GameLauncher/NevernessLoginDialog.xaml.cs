using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Starward.Platforms.Neverness;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;

namespace Starward.Features.GameLauncher;

public sealed partial class NevernessLoginDialog : ContentDialog
{
    private readonly NevernessLoginSession _session;
    private readonly CancellationTokenSource _dialogCts;
    private readonly CancellationTokenRegistration _hostCancelRegistration;
    private int _resendCountdown;
    private bool _isBusy;

    public NevernessLoginDialog(NevernessLoginSession session, CancellationToken hostCancellationToken)
    {
        _session = session;
        _dialogCts = CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken);
        this.InitializeComponent();
        this.Closed += NevernessLoginDialog_Closed;
        ClearSessionButton.Visibility = _session.HasSavedSession ? Visibility.Visible : Visibility.Collapsed;
        OfficialFallbackButton.Visibility = _session.CanFallbackToOfficial ? Visibility.Visible : Visibility.Collapsed;

        _hostCancelRegistration = hostCancellationToken.Register(() =>
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                try
                {
                    this.Hide();
                }
                catch { }
            });
        });
    }

    private void NevernessLoginDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _hostCancelRegistration.Dispose();
        try
        {
            _dialogCts.Cancel();
        }
        catch { }
        _dialogCts.Dispose();
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(message))
        {
            BusyTextBlock.Text = message;
        }
        PhoneTextBox.IsEnabled = !busy;
        CodeTextBox.IsEnabled = !busy;
        RememberCheckBox.IsEnabled = !busy;
        ClearSessionButton.IsEnabled = !busy;
        OfficialFallbackButton.IsEnabled = !busy;
        SignInButton.IsEnabled = !busy;
        SendCodeButton.IsEnabled = !busy && _resendCountdown <= 0;
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }

    private async void SendCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _resendCountdown > 0)
        {
            return;
        }

        string phone = PhoneTextBox.Text.Trim();
        if (phone.Length != 11 || !long.TryParse(phone, out _))
        {
            ShowStatus("请输入有效的 11 位中国大陆手机号。", InfoBarSeverity.Warning);
            return;
        }

        StatusInfoBar.IsOpen = false;
        SetBusy(true, "正在发送验证码...");
        try
        {
            await _session.SendSmsAsync(phone, _dialogCts.Token);
            ShowStatus("验证码已发送，请注意查收短信。", InfoBarSeverity.Success);
            _ = RunResendCountdownAsync();
            CodeTextBox.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowStatus(NevernessLoginSession.FormatErrorMessage(ex), InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RunResendCountdownAsync()
    {
        _resendCountdown = 60;
        try
        {
            while (_resendCountdown > 0 && !_dialogCts.IsCancellationRequested)
            {
                SendCodeButton.IsEnabled = false;
                SendCodeButton.Content = $"{_resendCountdown}s 后重试";
                await Task.Delay(1000, _dialogCts.Token);
                _resendCountdown--;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _resendCountdown = 0;
            if (!_dialogCts.IsCancellationRequested)
            {
                SendCodeButton.Content = "发送验证码";
                SendCodeButton.IsEnabled = !_isBusy;
            }
        }
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e)
    {
        await TrySignInAsync();
    }

    private async void CodeTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await TrySignInAsync();
        }
    }

    private async Task TrySignInAsync()
    {
        if (_isBusy)
        {
            return;
        }

        string phone = PhoneTextBox.Text.Trim();
        string code = CodeTextBox.Text.Trim();
        if (phone.Length != 11 || !long.TryParse(phone, out _))
        {
            ShowStatus("请输入有效的 11 位中国大陆手机号。", InfoBarSeverity.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(code))
        {
            ShowStatus("请输入短信验证码。", InfoBarSeverity.Warning);
            return;
        }

        StatusInfoBar.IsOpen = false;
        SetBusy(true, "正在登录并移交游戏会话...");
        try
        {
            bool remember = RememberCheckBox.IsChecked == true;
            await _session.SignInWithSmsAsync(phone, code, remember, _dialogCts.Token);
            this.Hide();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowStatus(NevernessLoginSession.FormatErrorMessage(ex), InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ClearSessionButton_Click(object sender, RoutedEventArgs e)
    {
        _session.ClearSavedSession();
        ClearSessionButton.Visibility = Visibility.Collapsed;
        ShowStatus("已清除本机保存的异环登录会话。", InfoBarSeverity.Informational);
    }

    private void OfficialFallbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }
        SetBusy(true, "正在切换到官方启动器登录...");
        _ = _session.RequestOfficialFallbackAsync("用户在登录弹窗中切换为官方启动器登录");
        this.Hide();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        this.Hide();
    }
}
