<div align="center">

<img src="https://raw.githubusercontent.com/mzh2077/SNNUAutoLogin-GUI/main/Assets/app_256.png" width="72" alt="应用图标">

<h1 align="center">SNNUAutoLogin-GUI</h1>

陕西师范大学校园网自动登录工具，原生 WinUI 3 客户端。

<a href="https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest"><img src="https://img.shields.io/github/v/release/mzh2077/SNNUAutoLogin-GUI?label=release&amp;color=2E7D32" alt="最新版本"></a>
<img src="https://img.shields.io/badge/.NET-8.0-512BD4" alt=".NET 8">
<img src="https://img.shields.io/badge/WinUI-3%20%2F%20WASDK%201.8-0067C0" alt="WinUI 3">
<img src="https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0-555555" alt="License">

[功能特性](#核心特性) · [界面预览](#界面预览) · [下载安装](#快速开始) · [常见问题](#常见问题)

</div>

## 核心特性

<table>
  <tr>
    <td width="50%" valign="top"><strong>后台静默登录</strong><br>开机自启，驻留系统托盘，自动完成门户认证。</td>
    <td width="50%" valign="top"><strong>断线自动重连</strong><br>网络波动或会话过期后自动重新登录。</td>
  </tr>
  <tr>
    <td width="50%" valign="top"><strong>多运营商出口</strong><br>校园网直连、移动、联通、电信按网络自动匹配。</td>
    <td width="50%" valign="top"><strong>连接规则</strong><br>按有线、任意 Wi-Fi 或指定 SSID 匹配账号与运营商。</td>
  </tr>
  <tr>
    <td width="50%" valign="top"><strong>在线设备管理</strong><br>查看会话、下线其它设备，可配合守卫自动恢复。</td>
    <td width="50%" valign="top"><strong>原生 WinUI 3 界面</strong><br>跟随系统深浅色，支持验证码与贴边收起。</td>
  </tr>
</table>

## 界面预览

<!-- 图片占位：四张截图放到 docs/screenshots/ 下，替换下面的 src 即可；建议宽度不小于 760px，主界面浅色 / 深色各一张。 -->
<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/screenshots/main-light.png" width="380" alt="主界面 - 浅色模式">
      <br><sub>主界面 · 浅色模式</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/screenshots/main-dark.png" width="380" alt="主界面 - 深色模式">
      <br><sub>主界面 · 深色模式</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/screenshots/settings-advanced.png" width="380" alt="高级设置与自动重连">
      <br><sub>高级设置与自动重连</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/screenshots/tray-menu.png" width="380" alt="系统托盘菜单与气泡通知">
      <br><sub>系统托盘菜单与气泡通知</sub>
    </td>
  </tr>
</table>

## 快速开始

前往 [Releases](https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest) 下载 Windows 客户端：

- `SNNUAutoLogin-Setup-<版本>.exe`：安装版，可覆盖升级，卸载时会清理本地配置和凭据。
- `SNNUAutoLogin-Portable-<版本>-win-x64.zip`：便携包，完整解压后直接运行其中的 EXE。

1. 连接校园网后打开客户端，填写学号、密码并选择运营商。
2. 点击「立即登录」，门户要求验证码时按提示输入。
3. 在设置中按需开启「开机自动登录」「断线自动重连」和「关闭时驻留托盘」。

> [!NOTE]
> 发布包自带 .NET 运行时，不需要另外安装依赖。支持 Windows 10 2004 及以上和 Windows 11（x64）。

> [!WARNING]
> 安装包没有购买代码签名，首次运行如被 SmartScreen 拦截，点「更多信息」→「仍要运行」。开启「关闭时驻留托盘」后，关闭窗口不会退出后台；要彻底退出请从托盘菜单操作。

Linux 与 macOS 客户端仍在测试中，包名带 `-beta`，和 Windows 包放在同一个 Release。详见 [Linux 说明](Linux/README.md) · [macOS 说明](Mac/README.md)。

## 常见问题

- **需要另外安装 .NET 运行时吗？** 不需要，发布包自带运行时。
- **支持哪些系统？** Windows 10 2004 及以上、Windows 11（x64）。
- **浏览器能上网，为什么守卫显示异常？** 先在守卫卡片点「立即检测一次」，再到「在线设备」点刷新。守卫只探测目标地址，设备列表来自校园网门户；探测通过但列表读取失败时会跳过本轮。域名或网址走 HTTP(S)，收到 2xx 才算通过；纯 IP 走 ping。
- **配置和密码存在哪？** 设置保存在 `%LOCALAPPDATA%\SNNUAutoLogin`，密码使用当前 Windows 用户的 DPAPI 加密；Linux 可保存到系统密钥环。
- **怎么彻底退出后台？** 开启「关闭时驻留托盘」后关闭窗口不会退出，从托盘菜单退出即可。
- **怎么反馈问题？** 运行 `SNNUAutoLogin.exe --diag`，日志写入 `%TEMP%\snnu_diag.txt`；附上客户端版本、系统版本、网络接入方式和复现步骤，分享前遮盖学号、IP 和 MAC 地址。

<details>
<summary>点击展开本地构建指南</summary>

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

</details>

## 说明与许可

本项目为非官方客户端，仅用于个人校园网便捷登录与学习交流，与陕西师范大学官方无关。开发者不收集任何账号密码，登录请求只发送给学校认证门户；请遵守学校的网络使用规定，不要滥用多设备下线或频繁重连。

按 [PolyForm Noncommercial License 1.0.0](LICENSE) 授权，主要作者 [mzh2077](https://github.com/mzh2077) 和 [marike86](https://github.com/marike86)，分发时请保留 [NOTICE](NOTICE) 中的署名声明。
