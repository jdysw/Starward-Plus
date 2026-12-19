# Starward+

> **Starward+** 是基于 [Scighost/Starward](https://github.com/Scighost/Starward) 扩展的多平台开源游戏启动器。

Starward+ 在完整保留上游 Starward 对米哈游全系 PC 游戏支持的基础上，通过低侵入式多平台架构（`Starward.Platforms`）将多款热门第三方 PC 游戏与自定义本地游戏统一整合到同一启动器中，目标是完整替代各官方启动器：

- 完整保留上游 Starward 全部能力（米哈游全系、游戏时长记录、账号切换、截图浏览、抽卡记录、切服等），并扩展**绝区零官方全历史调频统计同步**与本地/官方合并视图
- 统一「多平台游戏」入口：**鸣潮**、**明日方舟：终末地**、**明日方舟**、**蓝色星原：旅谣**、**异环**、**白银之城**（支持官方下载、增量更新、校验修复、预下载，以及抽卡记录、实时便笺、战绩与公告）
- 支持**自定义本地 PC 游戏**（自定义 `.exe`、启动参数、图标与背景、时长与截图管理）
- 支持**多目标云备份与恢复**（WebDAV / S3 / 本地同步目录，凭据本地加密存储，支持可选增量截图上传）
- 支持**便携版应用内自动更新**（基于 GitHub Releases，默认启用 GitHub 代理加速，可在设置中关闭或自定义代理）并改善第三方 Windows Shell / 托盘兼容性
- 原生适配 **Scoop** 便携分发（`config.ini` / `Data` / `Cache` 自动持久化、自动识别 Scoop 托管模式并跳过内置覆盖更新）
- 兼容 **AUTO-MAS** 等自动化工具：支持 `starward://startgame/<game>?silent=1` URL 协议与 `Starward.exe startgame --biz <game>` 无头启动

## 安装

首先，您的设备需要满足以下要求：

- Windows 10 1809 (17763) 及以上的版本
- 已安装 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2)
- 已安装 [WebP 映像扩展](https://apps.microsoft.com/detail/9pg2dk419drg)
- 为了更好的使用体验，请在系统设置中开启**透明效果**和**动画效果**

> [WebP 映像扩展](https://apps.microsoft.com/detail/9pg2dk419drg) 一般情况下系统自带，如果程序无法正常显示背景图片请自行检查是否安装。

在 GitHub Release 下载对应 CPU 架构的压缩包，解压后运行 `Starward.exe` 并按提示操作；也可使用仓库内置的 `scoop/publish-scoop.ps1` 与 `scoop/starward-plus.json` 通过 **Scoop** 安装与管理。

### 更新

- **便携版**：在「设置 → 关于」点击检查更新即可自动下载、校验并重启更新；默认启用 **GitHub 代理加速**（内置多节点自动回退），可在同一页面关闭或填写自定义代理前缀。
- **Scoop 托管版**：自动跳过内置覆盖更新，请使用 `scoop update starward-plus` 更新，避免影响 Scoop 持久化目录。

### 版本号规则

Starward+ 采用 `<上游版本>.<修订号>` 四段式版本号（例如 `0.19.6.5`）：前三段与所基于的 [Scighost/Starward](https://github.com/Scighost/Starward) 上游版本保持一致，第四段在 Starward+ 自身发版时递增。

## 开发

在本地编译应用，需要安装 .NET 11 SDK 与 Visual Studio 2022 及以上版本，并选择以下负载：

- .NET 桌面开发
- 使用 C++ 的桌面开发
- 通用 Windows 平台开发

## 致谢

- 上游原项目：[Scighost/Starward](https://github.com/Scighost/Starward)（MIT）
- 多平台协议参考（均采用 MIT 许可证）：[CaiBai-Fish/Starward](https://github.com/CaiBai-Fish/Starward)、[NagiYume/Starward](https://github.com/NagiYume/Starward)、[PaperKito/Arietta](https://github.com/PaperKito/Arietta)、[Sparkle0v0Hxl/HuaXiaoLing-Launcher](https://github.com/Sparkle0v0Hxl/HuaXiaoLing-Launcher)、[Tobiichi-Origuchi/nte_patcher](https://github.com/Tobiichi-Origuchi/nte_patcher)

## 说明

本项目为**个人自用项目**，按个人实际需求随缘维护与更新。
