using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Helpers;
using Starward.Platforms.Custom;
using System;
using System.IO;

namespace Starward.Features.Platforms;

public sealed partial class AddCustomGameDialog : ContentDialog
{
    public CustomGameRecord? CreatedRecord { get; private set; }

    public AddCustomGameDialog()
    {
        InitializeComponent();
    }

    private async void Button_PickExe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await FileDialogHelper.PickSingleFileAsync(this.XamlRoot, ("Executable", ".exe"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                TextBox_ExePath.Text = path;
                if (string.IsNullOrWhiteSpace(TextBox_Name.Text))
                {
                    TextBox_Name.Text = Path.GetFileNameWithoutExtension(path);
                }
            }
        }
        catch { }
    }

    private async void Button_PickIcon_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await FileDialogHelper.PickSingleFileAsync(this.XamlRoot, ("PNG", ".png"), ("JPEG", ".jpg"), ("WEBP", ".webp"), ("ICO", ".ico"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                TextBox_IconPath.Text = path;
            }
        }
        catch { }
    }

    private async void Button_PickBackground_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await FileDialogHelper.PickSingleFileAsync(this.XamlRoot, ("PNG", ".png"), ("JPEG", ".jpg"), ("WEBP", ".webp"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                TextBox_BackgroundPath.Text = path;
            }
        }
        catch { }
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string name = TextBox_Name.Text?.Trim() ?? "";
        string exePath = TextBox_ExePath.Text?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("请输入游戏名称。");
            args.Cancel = true;
            return;
        }
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            ShowError("请选择有效的 .exe 启动程序路径。");
            args.Cancel = true;
            return;
        }

        string? iconPath = string.IsNullOrWhiteSpace(TextBox_IconPath.Text) ? null : TextBox_IconPath.Text.Trim();
        string? bgPath = string.IsNullOrWhiteSpace(TextBox_BackgroundPath.Text) ? null : TextBox_BackgroundPath.Text.Trim();
        string? launchArgs = string.IsNullOrWhiteSpace(TextBox_LaunchArgs.Text) ? null : TextBox_LaunchArgs.Text.Trim();

        CreatedRecord = new CustomGameRecord
        {
            Id = $"custom_{Guid.NewGuid():N}"[..19],
            Name = name,
            ExePath = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath),
            LaunchArguments = launchArgs,
            IconPath = iconPath,
            BackgroundPath = bgPath,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private void ShowError(string message)
    {
        TextBlock_Error.Text = message;
        TextBlock_Error.Visibility = Visibility.Visible;
    }
}
