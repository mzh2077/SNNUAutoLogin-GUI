<p align="center">
  <img src="https://raw.githubusercontent.com/mzh2077/SNNUAutoLogin-GUI/main/Assets/app_256.png" width="72" alt="应用图标">
</p>

<h1 align="center">SNNUAutoLogin-GUI</h1>

<p align="center">陕西师范大学校园网自动登录工具，原生 WinUI 3 客户端。</p>

<p align="center">
  <a href="https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest"><img src="https://img.shields.io/github/v/release/mzh2077/SNNUAutoLogin-GUI?label=release&amp;color=2E7D32" alt="最新版本"></a>
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4" alt=".NET 8">
  <img src="https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0-555555" alt="License">
</p>

<!-- 截图占位：替换为一张带阴影的主界面干净截图（不要拼图），建议命名为 docs/screenshots/main.png -->
<p align="center">
  <img src="docs/screenshots/windows-overview.jpg" alt="SNNUAutoLogin 主界面" width="760">
</p>

## 功能

- **后台静默登录**：开机自启后驻留系统托盘，自动完成认证，不需要一直开着窗口。
- **断线自动重连**：网络波动或会话过期后自动重新登录，也可以手动触发。
- **多种出口**：支持校园网直连和移动、联通、电信，按当前网络自动选择账号与运营商。
- **连接规则**：可按有线、任意 Wi-Fi 或指定 Wi-Fi 名称匹配账号，没有命中时回退到默认账号。
- **原生 WinUI 3 界面**：跟随系统深浅色；支持图形验证码、贴边自动收起；可查看并下线同时在线设备。

## 快速开始

前往 [Releases](https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest) 下载 Windows 包：

- `SNNUAutoLogin-Setup-<版本>.exe`：安装版，可覆盖升级，卸载时会清理本地配置和凭据。
- `SNNUAutoLogin-Portable-<版本>-win-x64.zip`：便携包，完整解压后直接运行其中的 EXE。

1. 先连接校园网，再打开客户端。
2. 在「默认账号与出口」填入学号和密码，选择校园网直连或实际使用的运营商。
3. 点击「立即登录」；门户要求验证码时按提示输入。之后可在设置中打开「开机自动登录」「断线自动重连」和「关闭时驻留托盘」。

> [!NOTE]
> 发布包自带 .NET 运行时，不需要另外安装依赖。支持 Windows 10 2004 及以上和 Windows 11（x64）。

> [!WARNING]
> 安装包没有购买代码签名，首次运行如果被 SmartScreen 拦截，点「更多信息」→「仍要运行」。开启「关闭时驻留托盘」后，关闭窗口不会退出后台；要彻底退出请从托盘菜单操作。

## 其它平台（Beta）

Linux 与 macOS 客户端还在测试中，包名带 `-beta`，与 Windows 包放在同一个 Release：

- Linux：x64 的 AppImage、tar.gz 便携包，以及 Ubuntu 24.04 和 Debian 13 的 deb 压缩包，见 [Linux/README.md](Linux/README.md)。
- macOS：macOS 13 及以上的 ARM64 压缩包，ad-hoc 签名，首次打开需在 Finder 中右键选择「打开」，见 [Mac/README.md](Mac/README.md)。

<details>
<summary>更多说明：连接规则、在线设备守卫、贴边收起与排障</summary>

### 连接规则与在线设备

连接规则可以按有线、任意 Wi-Fi 或指定 Wi-Fi 名称选择账号和运营商。无线网络优先匹配指定名称，没有命中规则时使用默认账号。

「在线设备」列出当前账号的会话，可以下线其他设备或断开本机。开启断线自动重连后，主动断开本机也可能再次登录。

下线或断开操作超过 8 秒未获确认时会提示先核对结果，界面仍可使用；刷新在线设备列表后再决定是否重试。

### 同时在线设备守卫

守卫默认关闭。在线设备数量超过设定阈值后，才会检测指定目标的连通性；探测失败时尝试断开本机并重新认证。

如果浏览器能上网，守卫却显示异常：先在守卫卡片点「立即检测一次」，再到「在线设备」点刷新。前者只测目标地址，后者查询校园网门户；探测通过但设备列表读取失败时，守卫会跳过本轮。域名或网址走 HTTP(S) 直连，收到 2xx 才算通过；纯 IP 地址走 ping，两者都受配置中的超时限制。

### 窗口贴边收起

窗口贴近屏幕左、右或上边缘后，移开鼠标会自动收起；移到边缘露出的细条即可展开。拖离边缘可保持展开，编辑输入框、拖动窗口或打开弹窗时暂停收起。任务栏占用的边缘和两块显示器之间的接缝不收起。

### 本地数据与排障

Windows 设置保存在 `%LOCALAPPDATA%\SNNUAutoLogin`，密码使用当前 Windows 用户的 DPAPI 加密后保存在本地。Linux 可将密码保存到系统密钥环，或仅在后台进程运行期间使用。

Windows 上可运行 `SNNUAutoLogin.exe --diag`，结果写入 `%TEMP%\snnu_diag.txt`。反馈问题时请附客户端版本、系统版本、网络接入方式和复现步骤；分享日志前请遮盖学号、IP 和 MAC 地址。

</details>

## 本地构建

技术栈：C# / .NET 8 / WinUI 3 / Windows App SDK 1.8，发布包自包含运行时。Linux（Python + GTK4）与 macOS（SwiftUI）客户端的后台同样复用仓库中的 `Shared/SNNUAutoLogin.Core.csproj`。

需要 .NET 8 SDK，从仓库根目录执行：

```powershell
git clone https://github.com/mzh2077/SNNUAutoLogin-GUI.git
cd SNNUAutoLogin-GUI
dotnet build SNNUAutoLogin.csproj -c Release -p:Platform=x64
dotnet run --project tests/StartupTests -c Release
dotnet run --project tests/CredentialTests -c Release
dotnet run --project tests/DeviceListTests -c Release
dotnet run --project tests/GuardTests -c Release
```

生成 Windows 安装版和便携包还需要安装 Inno Setup 6：

```powershell
./tools/build_release.ps1
```

Linux 的构建与打包见 [Linux/README.md](Linux/README.md)，macOS 见 [Mac/README.md](Mac/README.md)。

## 说明与许可

本项目为非官方客户端，仅用于个人校园网便捷登录与学习交流，与陕西师范大学官方无关。开发者不收集任何账号密码，登录请求只发送给学校认证门户；请遵守学校的网络使用规定，不要滥用多设备下线或频繁重连。

按 [PolyForm Noncommercial License 1.0.0](LICENSE) 授权，主要作者 [mzh2077](https://github.com/mzh2077) 和 [marike86](https://github.com/marike86)，分发时请保留 [NOTICE](NOTICE) 中的署名声明。
