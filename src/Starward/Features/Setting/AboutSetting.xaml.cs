using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using Starward.Features.Update;
using System;
using System.Threading.Tasks;


namespace Starward.Features.Setting;

public sealed partial class AboutSetting : PageBase
{


    private readonly ILogger<AboutSetting> _logger = AppConfig.GetLogger<AboutSetting>();


    public AboutSetting()
    {
        this.InitializeComponent();
    }




    /// <summary>
    /// 预览版
    /// </summary>
    public bool EnablePreviewRelease
    {
        get; set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.EnablePreviewRelease = value;
            }
        }
    } = AppConfig.EnablePreviewRelease;


    /// <summary>
    /// 默认启用 GitHub 代理加速更新
    /// </summary>
    public bool EnableGitHubProxy
    {
        get; set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.EnableGitHubProxy = value;
            }
        }
    } = AppConfig.EnableGitHubProxy;


    /// <summary>
    /// 自定义 GitHub 代理前缀（留空使用内置默认代理）
    /// </summary>
    public string GitHubProxyUrl
    {
        get; set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.GitHubProxyUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
    } = AppConfig.GitHubProxyUrl ?? string.Empty;


    /// <summary>
    /// 是否由 Scoop 托管安装
    /// </summary>
    public bool IsScoopManaged => AppConfig.IsScoopManaged;


    /// <summary>
    /// 是最新版
    /// </summary>
    public string? LatestVersion { get; set => SetProperty(ref field, value); }


    /// <summary>
    /// 更新错误文本
    /// </summary>
    public string? UpdateErrorText { get; set => SetProperty(ref field, value); }


    /// <summary>
    /// 检查更新
    /// </summary>
    /// <returns></returns>
    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        try
        {
            LatestVersion = null;
            UpdateErrorText = null;
            var release = await AppConfig.GetService<UpdateService>().GetLatestVersionAsync();
            _ = NuGetVersion.TryParse(AppConfig.AppVersion, out var currentVersion);
            _ = NuGetVersion.TryParse(release.Version, out var newVersion);
            if (newVersion! > currentVersion!)
            {
                new UpdateWindow { NewVersion = release }.Activate();
            }
            else
            {
                LatestVersion = release.Version;
            }
        }
        catch (Exception ex)
        {
            UpdateErrorText = ex.Message;
            _logger.LogError(ex, "Check update");
        }
    }




}
