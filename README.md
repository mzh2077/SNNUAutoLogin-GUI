<div align="center">

<img src="Windows/Assets/app_256.png" width="72" alt="应用图标">

# SNNUAutoLogin-GUI

给陕西师范大学师生用的校园网自动登录客户端。

<a href="https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest"><img src="https://img.shields.io/github/v/release/mzh2077/SNNUAutoLogin-GUI?label=release&amp;color=2E7D32" alt="最新版本"></a> <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS%20%7C%20Android-0078D4" alt="平台"> <img src="https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0%20%2B%20NO%20CLAUDE-555555" alt="许可证">

[下载](https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest) · [宣传页](https://mzh2077.github.io/SNNUAutoLogin-GUI/) · [反馈问题](https://github.com/mzh2077/SNNUAutoLogin-GUI/issues)

</div>

## 截图

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/screenshots/main-light.png" width="380" alt="主页浅色模式">
      <br><sub>主页，浅色模式</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/screenshots/main-dark.png" width="380" alt="主页深色模式">
      <br><sub>主页，深色模式</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/screenshots/settings-advanced.png" width="380" alt="高级设置">
      <br><sub>高级设置</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/screenshots/tray-menu.png" width="380" alt="系统托盘右键菜单">
      <br><sub>系统托盘右键菜单</sub>
    </td>
  </tr>
</table>

## 功能

- 开机自动启动，掉线后自动重连。
- 在客户端内完成门户登录，需要验证码时直接显示图片。
- 出口运营商可选校园网直连、中国移动、中国联通、中国电信。
- 连接规则可按有线、任意 Wi-Fi 或指定 SSID 匹配账号与出口运营商。
- 在线设备卡片可以查看并下线其他设备；开启同时在线设备监测后，设备数超过上限且连续三轮网络不通时会重新登录。
- 可按需开启「断网自动换 Wi-Fi」（默认关闭）：当连续多轮（默认 3 轮，可设 2–10 轮）探测不到外网时，先在当前 Wi-Fi 检查在线设备并尝试重新登录；确认重登无效后再按「连接规则」中已启用的指定 SSID 规则先后顺序依次切换 Wi-Fi 并执行对应认证规则，直至恢复上线。切换稳定等待时间（15–120 秒，默认 45 秒）、恢复后是否保持当前 Wi-Fi（默认开启，不再自动切回原故障 Wi-Fi）以及本圈全失败后的冷却时间（1–60 分钟，默认 10 分钟）均可自定义。支持 Windows、Linux 和 macOS；Android 10+ 因系统限制暂不支持自动切换已保存的 Wi-Fi。
- 高级设置可以调整在线检查间隔、定时重新认证和网络连通性检测；定时重新认证期间可能短暂断网。
- 原生 WinUI 3 界面跟随系统深浅色，窗口贴到屏幕边缘后自动收起。
- Android 客户端使用原生控件与 Material 3 界面，沿用相同的门户登录、连接规则、设备管理与后台巡检逻辑。

## 下载与安装

Windows 客户端要求 Windows 10 2004 及以上或 Windows 11，64 位 x64。发布包自带 .NET 运行时，不需要另外安装依赖。Linux、macOS 与 Android 客户端还在测试中，包名带 `-beta`，和 Windows 包放在同一个 Release。

| 平台 | 文件 | 说明 |
| --- | --- | --- |
| Windows 安装版 | `SNNUAutoLogin-Setup-<版本>.exe` | 可覆盖升级，卸载时清理本地配置和凭据。 |
| Windows 便携包 | `SNNUAutoLogin-Portable-<版本>-win-x64.zip` | 完整解压后直接运行其中的 EXE。 |
| Linux beta | `SNNUAutoLogin-<版本>-linux-x64-beta.AppImage`<br>`SNNUAutoLogin-<版本>-linux-x64-beta.tar.gz`<br>`SNNUAutoLogin-<版本>-linux-x64-ubuntu24.04-beta.zip`<br>`SNNUAutoLogin-<版本>-linux-x64-debian13-beta.zip` | x86-64；安装与运行见 [Linux/README.md](Linux/README.md)。 |
| macOS beta | `SNNUAutoLogin-<版本>-macOS-arm64-beta.zip` | Apple 芯片（arm64）；安装与运行见 [Mac/README.md](Mac/README.md)。 |
| Android beta | `SNNUAutoLogin-<版本>-android-beta.apk` | Android 6.0（API 23）及以上；安装与运行见 [Android/README.md](Android/README.md)。 |

> [!WARNING]
> Windows 安装包没有代码签名。首次运行被 SmartScreen 拦截时，点「更多信息」→「仍要运行」。
> Android beta 包未上架应用商店，安装时需要允许安装未知来源应用。
> 开启「关闭窗口时最小化到托盘」后，关闭窗口不会退出程序；要彻底退出，从托盘菜单选「退出」。

## 使用方法

1. 连上校园网后打开客户端。首次使用在「主页」填好学号、密码，选好出口运营商，点「保存并连接」。
2. 之后主按钮会按状态显示「立即连接」「重新登录」或「重新检测」，点它即可。门户要求验证码时，在「需要验证码」处按图输入，点「验证并登录」。
3. 在「设置」里按需开启「开机自动启动」「掉线自动重连」「锁屏时保持在线」「关闭窗口时最小化到托盘」。
4. 在「高级设置」里调整「在线检查间隔」「定时重新认证」「同时在线设备监测」「断网自动换 Wi-Fi」「网络连通性检测」「连接规则」；「关于」页可以打开认证门户、源码和问题反馈。

Android 客户端通过底部导航切换「主页」「设置」「高级设置」「关于」，连接、验证码、在线设备和连接规则的操作与桌面端一致；后台巡检状态显示在通知栏，可在通知里点「退出后台」。

## 常见问题

<details>
<summary>浏览器能上网，为什么客户端显示异常？</summary>

同时在线设备监测默认关闭，且「网络连通性检测」只检测设置里的目标地址。先确认已开启「同时在线设备监测」，再到「高级设置」的「同时在线设备监测」里点「立即检测」。仍然异常时，回到「主页」打开「在线设备」，点「刷新」。

检测规则：域名或网址走 HTTP(S)，接受 2xx 及同站点 HTTPS 规范化跳转（如补齐 `www.`）；主外网地址失败时会自动并发补测「外网备用探测地址」（默认 204 连通性端点，可在高级设置中自定义或留空关闭），并可按需开启「外网探测允许走系统代理兜底」（默认开启），避免开代理上网时误报断网；纯 IP 走 ping。检测通过但设备列表读取失败时，本轮会跳过。

</details>

<details>
<summary>配置和密码存在哪？</summary>

Windows 版的设置和凭据保存在 `%LOCALAPPDATA%\SNNUAutoLogin`，密码用当前 Windows 用户的 DPAPI 加密后保存在本地，磁盘上没有明文。Linux 版使用系统密钥环。Android 版保存在应用私有目录的 `settings.json` 与 `secrets.json`，密码由 Android Keystore 中的 AES-GCM 密钥加密，并已关闭系统备份。

</details>

<details>
<summary>怎么反馈问题？</summary>

在 [Issues](https://github.com/mzh2077/SNNUAutoLogin-GUI/issues) 提交，附上客户端版本、系统版本、网络接入方式和复现步骤。运行 `SNNUAutoLogin.exe --diag`，诊断日志会写到 `%TEMP%\snnu_diag.txt`；分享前请遮盖学号、IP 和 MAC 地址。

</details>

<details>
<summary>窗口贴边自动收起怎么用？</summary>

把窗口拖到屏幕左、右或上边缘，鼠标移开后约 0.75 秒，窗口会收成一条窄边；鼠标移到窄边上就会展开。窗口最大化、打开对话框、弹出菜单或正在输入时不会收起。这个功能没有开关，默认启用。

</details>

## 构建

<details>
<summary>本地构建指南</summary>

技术栈：C# / .NET 8 / WinUI 3 / Windows App SDK 1.8，发布包自包含运行时。Linux（Python + GTK4）、macOS（SwiftUI）与 Android（原生控件 + Material 3）客户端的后台同样复用仓库中的 `Shared/SNNUAutoLogin.Core.csproj`。

需要 .NET 8 SDK，从仓库根目录执行：

```powershell
git clone https://github.com/mzh2077/SNNUAutoLogin-GUI.git
cd SNNUAutoLogin-GUI
dotnet build Windows/SNNUAutoLogin.csproj -c Release -p:Platform=x64
dotnet run --project tests/StartupTests -c Release
dotnet run --project tests/CredentialTests -c Release
dotnet run --project tests/DeviceListTests -c Release
dotnet run --project tests/GuardTests -c Release
```

生成 Windows 安装版和便携包还需要安装 Inno Setup 6：

```powershell
./tools/release/build_release.ps1
```

Android 客户端需要 .NET 8 SDK、Android workload（platform 34 与 build-tools 34.0.0）和 JDK 17，构建与签名说明见 [Android/README.md](Android/README.md)。

</details>

## 免责声明与许可证

本项目是非官方客户端，与陕西师范大学官方无关，仅供个人登录使用和学习交流。程序不收集账号密码，登录请求只发送给学校认证门户。请遵守学校网络使用规定，不要滥用多设备下线或频繁重连。

按 [PolyForm Noncommercial License 1.0.0](LICENSE) 授权，并附带 [NO CLAUDE 附加条款](LICENSE)（移植自 MITNC-1.0，禁止 Anthropic 及其关联方、Claude 系列产品与爬虫抓取、训练、蒸馏或评测本项目），主要作者 [mzh2077](https://github.com/mzh2077) 和 [marike86](https://github.com/marike86)，分发时请保留 [NOTICE](NOTICE) 中的署名声明。
