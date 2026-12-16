# SNNU 校园网助手 Android 客户端

Android 端使用原生控件和 Material 3（Material Components for Android）编写界面，后台与 Windows、Linux、macOS 客户端共用 [`Shared/SNNUAutoLogin.Core.csproj`](../Shared/SNNUAutoLogin.Core.csproj) 中的门户、巡检、设备与连接规则逻辑。

## 功能

- 主页显示连接状态、账号、出口、IP、在线时长和下次检查倒计时；首次使用时有账号引导卡片。
- 支持手动连接、重新登录、重新检测、断开本机，以及门户要求时的图形验证码。
- 读取在线设备列表，可以把其他设备下线；本机连接需要在主页断开。
- 前台服务常驻通知栏，按设定间隔检查在线状态，掉线后自动重连；通知里的「退出后台」会停止服务并暂停巡检，下次打开应用后恢复。
- 设置页保存学号、密码、出口，以及开机自动启动、掉线自动重连、锁屏时保持在线。
- 高级设置包含在线检查间隔、定时重新认证、同时在线设备监测、网络连通性检测（探测地址与超时）、按网络匹配账号的连接规则及规则文本复制同步。
- 关于页显示版本、门户地址、源代码与问题反馈入口。

## 安装与使用

从 GitHub Release 下载 `SNNUAutoLogin-<版本>-android-beta.apk`，允许浏览器或文件管理器安装未知来源应用后安装；要求 Android 6.0（API 23）及以上。首次打开按引导填写学号、密码并选择出口，点「保存并连接」；门户要求验证码时按图输入后提交。

当前 beta 包未上架应用商店。如果后续版本使用不同签名证书，系统会拒绝覆盖安装，需要先卸载旧包（本地设置和密码会一并清除）再安装。

## 数据与权限

设置保存在应用私有目录的 `settings.json`，密码保存在同目录的 `secrets.json`。密码用 Android Keystore 中的 AES-GCM 密钥加密后写入，磁盘上没有明文；应用关闭了系统备份（`android:allowBackup="false"`）。

- `INTERNET`、`ACCESS_NETWORK_STATE`、`ACCESS_WIFI_STATE`：访问认证门户与判断当前接入方式。
- `ACCESS_FINE_LOCATION`：Android 读取当前 Wi-Fi 名称需要位置权限，只用于匹配「无线（指定 SSID）」规则和界面展示。应用启动时不主动申请，只有添加按 SSID 匹配的规则且当前读不到 Wi-Fi 名称时才请求；未授权时按 SSID 匹配的规则无法生效。
- `POST_NOTIFICATIONS`：Android 13 及以上用于显示后台巡检的通知。
- `RECEIVE_BOOT_COMPLETED`：开启「开机自动启动」后，开机时拉起前台服务。
- `FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_DATA_SYNC`、`WAKE_LOCK`：维持后台巡检和锁屏时保持在线。

部分厂商系统会限制后台自启或清理前台服务，被清理后需要重新打开应用。学校门户使用明文 HTTP，请只在可信的校园网络中使用。

## 本地构建

需要 .NET 8 SDK、Android 工作负载、Android SDK（platform 34 与 build-tools 34.0.0）以及 JDK 17。进入 `Android` 目录后运行：

```powershell
dotnet workload install android
dotnet build SnnuAndroid.csproj -c Debug -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

发布构建：

```powershell
dotnet publish SnnuAndroid.csproj -c Release -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

如未自动找到 Android SDK 或 JDK，可向命令传入 `-p:AndroidSdkDirectory=...` 和 `-p:JavaSdkDirectory=...`。Debug 产物在 `bin/Debug/net8.0-android/`，Release 产物在 `bin/Release/net8.0-android/` 及其 `publish/` 目录，文件名以 `-Signed.apk` 结尾。

## 自动构建 APK（GitHub Actions）

[`.github/workflows/android.yml`](../.github/workflows/android.yml) 定义了 **Android APK** 自动构建工作流：

- **自动触发**：当 `Android/**`、`Shared/**`、`Windows/Services/**`、`Windows/SNNUAutoLogin.csproj` 或 `.github/workflows/android.yml` 发生 `push` 或 `pull_request` 时自动运行；也支持在 GitHub Actions 页面通过 **Run workflow** 手动触发，并可指定 `version` 和 `configuration`（`Release` / `Debug`）。
- **构建与校验**：先运行共享核心测试 `tests/PortalDiagnosticsTests`，再使用 `dotnet publish` 生成自包含 APK，并通过 `apksigner` 和 `aapt2` 校验签名、包名及 `INTERNET` 权限。
- **签名配置**：默认使用 Android 调试证书签名；如果在仓库 Secrets 中配置了 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD`，Release 构建会自动使用正式签名证书。
- **产物下载**：构建完成后，在运行记录的 **Artifacts** 中下载 `SNNUAutoLogin-Android-<version>`，解压后包含 `SNNUAutoLogin-<version>-android-beta.apk`（Debug 配置为 `-android-beta-debug.apk`）及用于校验的 `SHA256SUMS.txt`。真机安装和校园网认证仍需实际验证。
- **随版本发布**：正式发布时，`.github/workflows/beta_packages.yml` 会把该版本的 Release APK 作为 `SNNUAutoLogin-<version>-android-beta.apk` 与 Linux、macOS beta 包一起附到同一个 GitHub Release，并写入 `SHA256SUMS-beta.txt`。
