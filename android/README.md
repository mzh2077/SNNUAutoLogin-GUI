# SNNU 校园网助手（Android 版）

基于共享核心工程 [`Shared/SNNUAutoLogin.Core.csproj`](../Shared/SNNUAutoLogin.Core.csproj) 构建的 Android 客户端，采用 Windows 11 / WinUI 3（Fluent 2）浅色与深色自适应设计，功能与桌面端全面对齐。

## 主要功能

- **主页**：首次引导配置、实时连接状态卡（当前账号 / 出口 / IP / 已连接时长 / 下次检查倒计时）、内联图形验证码识别与刷新、在线设备查看与强制下线、快捷设置及折叠事件日志。
- **设置**：账号、出口运营商与本机加密凭据存储（Android Keystore `AES/GCM/NoPadding`），支持掉线自动重连、开机自动启动、息屏保活 / 息屏省电、前台守护常驻通知（含「立即重连」「断开连接」快捷按钮）。
- **高级设置**：在线检查间隔调节（4–120 秒）、定时重新认证、同时在线设备监测与校内外网络连通性探测、按网络类型 / Wi-Fi SSID 自动切换账号的连接规则管理、最近 2000 条原始诊断日志查看与导出。
- **关于**：版本号展示、GitHub Releases 更新检查、门户地址、源码仓库与问题反馈入口。

## 权限说明

- **网络与 Wi-Fi 状态**：判断当前网络接入方式并监听网络切换以触发重连。
- **精确位置权限（可选）**：仅在配置「指定 Wi-Fi 名称（SSID）」连接规则时按需申请，用于读取当前 Wi-Fi SSID。
- **前台服务与通知权限（Android 13+）**：用于展示「后台常驻通知」，减少系统息屏或切后台时误杀守护进程。
- **开机广播与唤醒锁**：用于开机自启与「息屏时保持在线」。

学校门户使用明文 HTTP（`202.117.144.205`），请仅在可信的校园网络环境下使用。

## 本地构建

安装 .NET 8 SDK、`android` 工作负载及其对应的 Android SDK 和 JDK。进入 `android` 目录后运行：

```powershell
dotnet workload install android
dotnet publish SnnuAndroid.csproj -c Release -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

如需生成本地调试包，可运行：

```powershell
dotnet build SnnuAndroid.csproj -c Debug -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

如未自动找到 Android SDK 或 JDK，可向命令传入 `-p:AndroidSdkDirectory=...` 和 `-p:JavaSdkDirectory=...`。

## 自动构建 APK 与固定签名（GitHub Actions）

[`.github/workflows/android.yml`](../.github/workflows/android.yml) 会在 `android/**`、`Shared/**`、`Services/**`、`SNNUAutoLogin.csproj` 或工作流本身变更时自动构建、签名并在 Android 14 模拟器上完成启动冒烟测试：

- **固定签名保证可覆盖升级**：仓库内置了固定的社区测试签名密钥 [`android/snnu-debug.keystore`](snnu-debug.keystore)（`fixed-debug`），确保每次 CI 构建出的 APK 签名完全一致，手机可直接覆盖升级并保留本地设置与凭据。
- **私有正式签名（可选）**：若仓库配置了 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD` secrets，工作流会优先使用你的私有正式证书（`release`）签名。
- **产物下载**：运行记录底部的 **Artifacts** 中提供 `SNNUAutoLogin-Android-<version>` 下载，解压后包含 `SNNUAutoLogin-<version>-android.apk` 与 `SHA256SUMS.txt`。
