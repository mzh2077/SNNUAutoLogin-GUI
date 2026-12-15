<p align="center">
  <img src="https://raw.githubusercontent.com/mzh2077/SNNUAutoLogin-GUI/main/Assets/app_256.png" width="88" alt="应用图标">
</p>

# SNNUAutoLogin-GUI

SNNU 校园网助手客户端。可以在 Windows 托盘后台运行，支持断线重连，也可以按宿舍 Wi-Fi、其他无线网络和有线网络分别配置账号。另有 Linux 桌面与命令行预览版，以及 macOS 的 SwiftUI 客户端。

<p>
  <img src="https://img.shields.io/badge/Windows-10%202004%2B%20%7C%2011-0078D4" alt="Windows 10 2004 及以上或 Windows 11">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4" alt=".NET 8">
  <img src="https://img.shields.io/badge/WinUI-3%20%2F%20Windows%20App%20SDK%201.8-0067C0" alt="WinUI 3 与 Windows App SDK 1.8">
  <img src="https://img.shields.io/badge/self--contained-%E6%97%A0%E9%9C%80%E8%BF%90%E8%A1%8C%E5%BA%93-2E7D32" alt="发布包自带运行时">
  <a href="https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest"><img src="https://img.shields.io/github/v/release/mzh2077/SNNUAutoLogin-GUI?label=version&amp;color=E05D29" alt="最新正式版本"></a>
</p>

[最新版本下载](https://github.com/mzh2077/SNNUAutoLogin-GUI/releases/latest)（Windows 安装版与便携包，以及标有 `beta` 的 Linux、macOS 客户端） · [反馈问题](https://github.com/mzh2077/SNNUAutoLogin-GUI/issues)

![Windows 客户端主界面，账号与在线设备均为演示数据](docs/screenshots/windows-overview.jpg)

<p align="center">
  <img src="docs/screenshots/windows-settings.jpg" width="48%" alt="设置页：账号与出口、自动连接与重连">
  <img src="docs/screenshots/windows-advanced.jpg" width="48%" alt="高级设置：在线检查间隔、定时重新认证、同时在线设备">
</p>

## 安装与登录

Windows 版支持 Windows 10 2004 及以上和 Windows 11（x64）。安装版下载文件名以 `Setup-<版本>.exe` 结尾的安装包，双击安装。1.6.1 提供单文件便携版，下载带 `Portable` 的 EXE 即可运行。较早版本的 ZIP 便携包需要完整解压。安装版可以覆盖升级，卸载时会清理本地配置和凭据。

1. 先连接校园网，再打开客户端。
2. 在「默认账号与出口」填写学号和密码，选择校园网直连或实际使用的运营商。
3. 点击「立即登录」。如果门户要求图形验证码，在窗口中输入后继续。
4. 按需打开「开机自动登录」「断线自动重连」和「关闭时驻留托盘」。想结束后台运行，可从托盘菜单退出。

窗口贴近屏幕左、右或上边缘后，移开鼠标会自动收起；移到边缘露出的细条即可展开。拖离边缘可保持展开，编辑输入框、拖动或打开弹窗时暂停收起。任务栏占用的边缘和两块显示器之间的接缝不收起。

设置中的认证门户地址可以直接打开。下线和断开操作超过 8 秒未获确认时会提示核对结果，界面仍可使用；刷新列表后再决定是否重试。

## 连接规则和同时在线设备监测

- **连接规则**可按有线、任意 Wi-Fi 或指定 Wi-Fi 名称选择账号和运营商。无线网络优先匹配指定名称，没命中规则时用默认账号。
- **在线设备**列出当前账号的会话。可下线其他设备，也可断开本机。开启自动重连后，本机断开后可能再次登录。
- **同时在线设备监测**默认关闭。在线设备超过设定阈值后，才会检查指定目标的连通性。探测失败时，守卫会尝试断开本机并重新认证。

### 浏览器能上网，守卫为什么仍显示异常？

先在守卫卡片点「立即检测一次」，再到「在线设备」点刷新。前者只测目标地址，后者查询校园网门户。如果探测通过但列表读取失败，守卫会跳过本轮。域名或网址走 HTTP(S) 直连，收到 2xx 才算通过。纯 IP 地址走 ping。两种探测都受配置中的超时限制。

## Linux 预览版

Linux 2.0.9 面向 Ubuntu 24.04 和 Debian 13（x64）。桌面端是 GTK4 + libadwaita 写的，跟系统原生控件一致，只依赖发行版自带的 `python3-gi`，桌面包本身只有几十 KB。桌面和命令行共用后台服务，安装桌面 `.deb` 前先安装同版本的命令行与服务包，也可以下载同时包含两种入口的便携包。登录后自启需要自行启用。Linux 安装包仍标为 beta，与 Windows 安装包放在同一个 Release 里，文件名带 `-beta`。 [Linux 安装与命令说明](https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/Linux/README.md)

## macOS 客户端

macOS 2.0.9 面向 macOS 13 及以上。界面用 SwiftUI + AppKit 写，带菜单栏图标和独立窗口；后台仍由同一套 .NET 核心（`Shared/SNNUAutoLogin.Core.csproj`）提供，通过 Unix 域套接字和界面通信，命令与 Linux 端一致。当前提供 GitHub Actions 构建的 ARM64 压缩包 `SNNUAutoLogin-<版本>-macOS-arm64-beta.zip`，和 Windows 包在同一个 Release 里，使用 ad-hoc 签名，首次打开需要在 Finder 里右键「打开」。无线名称受系统定位权限限制，读不到时按「不可靠」处理。 [macOS 构建与使用说明](https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/Mac/README.md) · [设计说明](https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/docs/macos.md)

## 本地数据与排障

Windows 设置保存在 `%LOCALAPPDATA%\SNNUAutoLogin`，密码使用当前 Windows 用户的 DPAPI 加密。Linux 可把密码保存到系统密钥环，或仅在后台进程运行期间使用。

Windows 上可运行 `SNNUAutoLogin.exe --diag`，结果在 `%TEMP%\snnu_diag.txt`。反馈时请附上客户端版本、系统版本、网络接入方式和复现步骤，分享日志前遮盖学号、IP 和 MAC 地址。

## 构建与测试

Windows 使用 .NET 8 SDK。从仓库根目录执行：

```powershell
dotnet build SNNUAutoLogin.csproj -c Release -p:Platform=x64
dotnet run --project tests/StartupTests -c Release
dotnet run --project tests/CredentialTests -c Release
dotnet run --project tests/DeviceListTests -c Release
dotnet run --project tests/GuardTests -c Release
```

安装 Inno Setup 6 后运行 `./tools/build_release.ps1` 可生成 Windows 安装版和 ZIP 便携版。Linux 后台用 .NET 10 SDK 构建，桌面端是 Python + GTK4，构建和打包步骤见 [Linux 开发说明](https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/Linux/README.md)。macOS 后台用 .NET 8 SDK 构建，前端需要 Xcode / Swift 5.9+，`bash Mac/packaging/build_app.sh` 生成 `.app` 和压缩包，见 [macOS 说明](https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/Mac/README.md)。

本项目为非官方客户端。请在自己的设备上使用，并遵守学校的网络使用规定。 [贡献者](https://github.com/mzh2077/SNNUAutoLogin-GUI/graphs/contributors)

## 许可证

本项目按 [PolyForm Noncommercial License 1.0.0](LICENSE) 授权。主要作者为 [mzh2077](https://github.com/mzh2077) 和 [marike86](https://github.com/marike86)，分发时请保留 [NOTICE](NOTICE) 中的署名声明。

