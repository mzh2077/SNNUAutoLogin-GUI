# SNNU 校园网助手 Android 客户端

Android 端使用原生控件和 Material 3（Material Components for Android）编写界面，后台与 Windows、Linux、macOS 客户端共用 [`Shared/SNNUAutoLogin.Core.csproj`](../Shared/SNNUAutoLogin.Core.csproj) 中的门户、巡检、设备与连接规则逻辑。

## 功能

- 界面使用 Material 3（Material Components for Android）与 XML 视图：底部导航只有「主页」「设置」两个顶级页面，「关于」从设置页底部进入独立二级页面；Android 12 及以上跟随系统动态取色，低版本使用应用品牌色板，支持深色模式、边到边显示、平板/横屏 600dp 居中与 200% 字体缩放。
- 主页顶部显示状态区（图标、标题、说明、语义色，覆盖已连接/正在认证/未连接/未接入校园网/认证失败等状态）与信息行（账号、出口、本机 IP、已连接时长、下次检查，无值时隐藏），首次使用显示账号引导；支持手动连接、重新登录、重新检测、断开本机，以及门户要求时的图形验证码。
- 主页「快捷设置」提供账号、出口、开机自动启动、掉线自动重连；「在线设备」与「最近事件」默认折叠，展开后读取或操作。
- 设置页分为「账号与出口」「通用」「高级」三组：通用包含开机自动启动、掉线自动重连、锁屏时保持在线、连接提醒开关、后台运行引导（电池优化白名单与国产系统自启动入口）及通知权限提示；高级包含在线检查间隔、定时重新认证、同时在线设备监测与设备数上限、网络连通性检测（探测地址与超时）、连接规则（增删改、上下移、复制/粘贴同步）。
- 前台服务常驻低重要性通知显示当前状态，通知含「重新连接」与「退出后台」操作；「连接提醒」渠道在掉线或认证失败时通知，可在设置页关闭。
- 监听 Wi-Fi 连接/断开回调并做 2 秒防抖，随后触发重新检测；认证请求通过进程网络绑定优先走 Wi-Fi。
- 快捷设置磁贴「校园网」点击触发重新登录并显示已连接/未连接；长按桌面图标有「立即连接」快捷方式。
- 关于页显示版本、认证门户地址、源代码、问题反馈、PolyForm Noncommercial 1.0 + NO CLAUDE 许可与图标致谢（Microsoft Fluent System Icons，MIT）。

### 界面预览（演示模式）

Debug 构建可用演示数据预览界面，不启动后台服务、不读写真实设置与账号、不发起任何认证或探测请求，每 2.5 秒在 5 种主页状态间轮换；展开「在线设备」「最近事件」可预览演示设备下线与演示日志复制/清空，设置页操作只改演示内存数据：

```bash
adb shell am start -n org.snnuautologin.prototype/.MainActivity --ez demo true
```

Release 构建不包含该入口；任务说明中的 `--demo` 在 Android 上等价于上述 Intent 布尔参数。

## 安装与使用

从 GitHub Release 下载 `SNNUAutoLogin-<版本>-android-beta.apk`，允许浏览器或文件管理器安装未知来源应用后安装；要求 Android 6.0（API 23）及以上。首次打开按引导填写学号、密码并选择出口，点「保存并连接」；门户要求验证码时按图输入后提交。

当前 beta 包未上架应用商店。如果后续版本使用不同签名证书，系统会拒绝覆盖安装，需要先卸载旧包（本地设置和密码会一并清除）再安装。

## 数据与权限

设置保存在应用私有目录的 `settings.json`，密码保存在同目录的 `secrets.json`。密码用 Android Keystore 中的 AES-GCM 密钥加密后写入，磁盘上没有明文；应用关闭了系统备份（`android:allowBackup="false"`）。旧版本保存的同一格式凭据可直接沿用。

- `INTERNET`、`ACCESS_NETWORK_STATE`、`ACCESS_WIFI_STATE`：访问认证门户、判断接入方式与绑定 Wi-Fi 网络。
- `ACCESS_FINE_LOCATION`：Android 12 及以下读取 Wi-Fi 名称需要；应用启动时不申请，只有保存或选择「无线（指定 SSID）」连接规则且当前读不到名称时才请求。
- `NEARBY_WIFI_DEVICES`（`neverForLocation`）：Android 13 及以上读取 Wi-Fi 名称改用该权限；仅在保存或选择按 SSID 匹配的连接规则时请求，拒绝后此类规则回退为不区分名称并在连接规则区显示一行说明。
- `POST_NOTIFICATIONS`：Android 13 及以上显示前台服务通知与连接提醒。仅在首次启动请求一次，拒绝后仍可使用，设置页显示说明行与系统通知设置入口，不重复弹窗。
- `RECEIVE_BOOT_COMPLETED`：开启「开机自动启动」后，开机时拉起前台服务。当前 `targetSdk=34`；Android 15 对 `targetSdk 35+` 应用从开机广播启动 `dataSync` 前台服务有限制，将来升级 targetSdk 时需改为 `specialUse` 或降级为 WorkManager 提醒。
- `FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_DATA_SYNC`、`WAKE_LOCK`：维持后台巡检和锁屏时保持在线（前台服务类型 `dataSync`）。
- `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`：设置页「后台运行」引导中跳转系统电池优化白名单；应用只展示说明与按钮，不强制弹窗，跳转失败时打开应用详情页。

明文 HTTP 通过 `res/xml/network_security_config.xml` 仅放行认证门户 `202.117.144.205`（Android 7 及以上生效）；Android 6 由 `android:usesCleartextTraffic="true"` 兼容。部分厂商系统会限制后台自启或清理前台服务，被清理后需要重新打开应用。请只在可信的校园网络中使用。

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
