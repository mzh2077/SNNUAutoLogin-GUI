# Android 端界面重做、功能补全与版本统一记录

本文件记录 2026-12-18 在分支 `feature/android-ui` 上完成的 Android 端界面重做、功能补全、图标替换与全仓库版本号统一工作。按任务要求，遇到不确定处采用保守方案并在此记录理由；本机可构建的步骤已实际执行，无法实机验证的项目在 §5 标明。

## 1. 阶段 0：现状调查

### 1.1 技术栈与构建

| 项目 | 实际情况 |
| --- | --- |
| 语言 | C#（.NET 8 Android / Xamarin.Android），不是 Kotlin/Java |
| 界面 | XML 视图 + Material Components for Android（`Xamarin.Google.Android.Material` 1.12.0.5，Material 3 主题），不是 Compose |
| 目标框架 | `net8.0-android`，`compileSdk` / `targetSdk` 34，`SupportedOSPlatformVersion`（minSdk）23 |
| 构建系统 | 没有 Gradle 工程（无 `gradlew`、`build.gradle`、AGP）；使用 `dotnet build` / `dotnet publish`，CI 见 `.github/workflows/android.yml` |
| 包名 | `org.snnuautologin.prototype`（`ApplicationTitle` 为 `SNNU 校园网助手`） |
| 版本 | `Android/SnnuAndroid.csproj`：`ApplicationDisplayVersion` 2.1.0，`ApplicationVersion` 20100（原 2.0.9 / 20009） |
| 资源目录 | `Android/Resources/`（不是 Gradle 的 `app/src/main/res/`），Manifest 为 `Android/Properties/AndroidManifest.xml` |
| Activity | `MainActivity`（`AppCompatActivity`），partial 文件 `MainActivity.Home.cs`、`MainActivity.Settings.cs`、`MainActivity.Advanced.cs` |
| Service / Receiver | `MonitorService` 前台服务（`ForegroundService.TypeDataSync`）、`BootReceiver` 监听 `BOOT_COMPLETED` |
| 凭据存储 | `AndroidCredentials`：`FilesDir/settings.json` + `FilesDir/secrets.json`，密码用 AndroidKeyStore 中 AES-GCM 密钥（别名 `snnuautologin_secrets_v1`）加密后存 `base64(iv).base64(ciphertext)`，磁盘无明文 |
| 与后端通信 | 直接引用并调用共享 C# 类库 `Shared/SNNUAutoLogin.Core.csproj`（`PortalClient`、`PortalPortDiscovery`、`LoginCoordinator`、`DeviceManager`、`DeviceGuardService`、`NetworkProbeService`、`ConnectionProfileResolver` 等），没有独立后台进程 |
| 认证门户 | `http://202.117.144.205`，端口集合 `8603/8601/8602/8605/8609/8604/8606/8607/8608/8610/8600`，登录路径 `/snnuportal/login` |
| 网络权限 | Manifest 已有 `INTERNET`、`ACCESS_NETWORK_STATE`、`ACCESS_WIFI_STATE`、`ACCESS_FINE_LOCATION`、`RECEIVE_BOOT_COMPLETED`、`FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_DATA_SYNC`、`POST_NOTIFICATIONS`、`WAKE_LOCK` |
| 本机工具链 | `android-toolchain/` 内已有 .NET 8.0.426（安装 android workload 34.0.43）、Android SDK（platform 34、build-tools 34.0.0）、JDK 17。实际使用 `dotnet build` 验证；未安装模拟器和真机 |

### 1.2 Windows 端界面与功能对照

对照 `Windows/MainWindow/MainWindow.xaml`、`MainWindow.xaml.cs` 与 Android 现有代码、资源：

| 功能 / 页面元素 | Windows 端 | Android 现状 | 本次处理 |
| --- | --- | --- | --- |
| 主页状态区（图标/标题/说明、5 种状态） | 有，文案见 `StateView` | 有文字，无状态图标 | 保留并补状态图标、语义色、统一文案到 `strings.xml` |
| 信息行（账号、出口、当前 IP、已连接时长、下次检查） | 有 | 有 | 保留，无值隐藏，骨架固定高度避免抖动 |
| 主按钮（立即连接/重新登录/重新检测） | 有 | 有 | 改为 Material 3 FilledButton，文案走资源 |
| 验证码面板 | 有 | 有 | 保留，输入改 OutlinedBox，文案走资源 |
| 快捷设置（账号、出口运营商、开机自动启动、掉线自动重连） | 有 | 有（卡片） | 改为 Material 3 列表行，保留原有功能 |
| 在线设备（刷新、下线、本机、错误重试） | 有 | 有 | 保留功能，默认折叠，展开后加载 |
| 最近事件（复制、清空） | 有 | 有 | 保留功能，默认折叠 |
| 设置：账号与出口（学号、密码、出口） | 有 | 有 | 迁入设置页「账号」分组，保留无改动逻辑 |
| 设置：自动连接（开机自启动、掉线自动重连、锁屏保持在线） | 有 | 有 | 迁入「通用」分组，保留 |
| 高级：检查间隔、定时重新认证 | 有 | 在独立「高级设置」页 | 合并进设置页「高级」分组，不再作为顶级页面 |
| 高级：同时在线设备监测、设备数上限、连通性检测 | 有 | 同上 | 合并进设置页「高级」分组 |
| 高级：连接规则（增删改、上下移、复制/粘贴同步） | 有 | 同上 | 合并进设置页「高级」分组 |
| 关于（版本、门户、源代码、反馈、许可证、致谢） | 有 | 独立底部导航页 | 改为设置页底部入口进入的二级页面，顶栏带返回 |
| 连接提醒通知（掉线/认证失败） | Windows 有系统通知 | 无独立提醒渠道 | 新增通知渠道与设置开关（默认开） |
| 后台运行引导（电池优化/自启动） | Windows 为托盘/启动项，不适用 | 无 | 设置页新增「后台运行」引导行 |
| 快捷设置磁贴、桌面快捷方式 | Windows 无对应 | 无 | Android 专属新增 |
| 通知权限被拒时的设置入口 | 不适用 | 每次启动重复申请 | 改为仅首次申请，拒绝后在设置页显示提示和系统设置入口 |
| 托盘、窗口置顶、检查更新、hosts 还原 | Windows 专属 | 不适用 | 不移植 |
| 凭据加密 | Windows 凭据管理（DPAPI） | 已是 Keystore AES-GCM | 保持现状，不改存储格式，老用户可直接升级 |
| 连接规则按 SSID | Windows 使用系统 Wi-Fi API | 需要位置/附近设备权限 | Android 13+ 改用 `NEARBY_WIFI_DEVICES`（`neverForLocation`），仅按 SSID 规则时请求，拒绝后回退 |

### 1.3 Android 工作流

`.github/workflows/android.yml`：在 `ubuntu-24.04` 上安装 .NET 8.0.428 + android workload、JDK 17、Android platform 34 / build-tools 34.0.0，运行 `tests/PortalDiagnosticsTests`，再执行 `dotnet publish Android/SnnuAndroid.csproj -c <Config> -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true -p:ApplicationDisplayVersion=... -p:ApplicationVersion=...`，用 `apksigner verify` 和 `aapt2 dump badging` 校验包名与 `INTERNET` 权限，产物为 `SNNUAutoLogin-<version>-android-beta[-debug].apk`。

### 1.4 本次采用的保守决定

| 编号 | 决定 | 理由 |
| --- | --- | --- |
| D1 | 保留 C# + XML 视图 + Material Components 技术栈，不迁移 Kotlin/Compose | 任务要求保留现有技术栈；项目无 Gradle，迁移成本高且无法在本机构建 |
| D2 | 主题继续基于 `Theme.Material3.DayNight.NoActionBar`，Android 12+ 通过 `DynamicColors.ApplyToActivityIfAvailable` 使用系统动态取色，低版本使用按种子色 `#1F6FD6`（次要色 `#2BC4A0`）生成的 Material 3 浅/深色板 | 满足 Material You 与低版本品牌色要求，不写死界面颜色 |
| D3 | 导航用底部导航栏两个顶级项（主页、设置）；关于作为设置页底部入口进入的二级页面，顶栏显示返回 | 任务只保留主页和设置两个主要页面；底栏两项比抽屉更简单直观 |
| D4 | 高级设置内容并入设置页「高级」分组（同一滚动页） | 任务要求设置分组为账号/通用/高级，且导航只有两个顶级页面；不再保留「高级」顶级页 |
| D5 | 去掉大面积卡片样式，改为 Material 3 列表/分区布局，卡片样式仅保留在必要容器（如有） | 避免任务禁止的「每区块套卡片阴影」「多层圆角卡片」AI 风格 |
| D6 | 启动画面使用 AndroidX `core-splashscreen`（`Xamarin.AndroidX.Core.SplashScreen` 1.2.0.3）与 `Theme.SNNUAutoLogin.Starting` 主题，图标取新自适应图标前景 | Android 12+ 原生支持，低版本由该 AndroidX 库兼容；版本为 NuGet 当前最新 1.2.0.3，若 restore 失败会回退为仅主题属性方案并记录 |
| D7 | 前台服务继续使用 `dataSync` 类型并保留 `FOREGROUND_SERVICE_DATA_SYNC` 权限，同时说明 Android 15 限制：当前 `targetSdk=34`，Android 15 的「禁止从 `BOOT_COMPLETED` 启动 dataSync 前台服务」限制针对 targetSdk 35+；若将来 targetSdk 升到 35，应改为 `specialUse` 或开机后降级为 WorkManager 定时检查 | 不新增 WorkManager 依赖，保持现有可用路径；本机可按当前 targetSdk 34 合法声明 |
| D8 | Android 13+ 读 SSID 权限改为 `NEARBY_WIFI_DEVICES`（`usesPermissionFlags="neverForLocation"`），Android 12 及以下保留 `ACCESS_FINE_LOCATION`；仅用户接触按 SSID 的连接规则时请求，拒绝后不区分 SSID 并在界面提示 | 符合 Android 13+ 权限要求，避免启动即申请权限 |
| D9 | 认证请求绑定 Wi-Fi 采用 `ConnectivityManager.BindProcessToNetwork(wifiNetwork)`（API 23+），在启动、网络变化及 Wi-Fi 回调时绑定当前 Wi-Fi 网络，无 Wi-Fi 时解绑；不修改 `Shared/` 中的 `PortalClient` | `PortalClient` 位于共享库且构造函数不开放 transport 注入，任务禁止改共享业务逻辑；进程级绑定可覆盖其内部所有新建连接，确保认证 HTTP 只走 Wi-Fi |
| D10 | 明文 HTTP 用 `network_security_config.xml` 仅放行认证门户 IP `202.117.144.205`；保留 `android:usesCleartextTraffic="true"` 仅因为 minSdk 23（Android 6）不支持 network security config，Android 7+ 该属性被配置覆盖 | Android 7+ 严格只放行门户主机，其他地址明文被禁止；Android 6 仍能登录校园网 |
| D11 | `MonitorService` 拆分为「运行状态」（低重要性常驻）与「连接提醒」（默认重要性，可在设置页关闭）两个渠道；常驻通知增加「重新连接」操作；掉线/认证失败时发送一次连接提醒 | 满足两个渠道和常驻操作要求，避免重复打扰 |
| D12 | 通知权限仅首次启动请求一次；用户拒绝后不重复弹窗，在设置页显示说明行和跳转系统通知设置的按钮 | 符合「拒绝后仍可用、不反复弹窗」要求 |
| D13 | Android 12+ 的「后台运行」引导优先尝试打开电池优化白名单（`ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`）；对小米/华为/荣耀/OPPO/vivo 尝试跳转厂商自启动管理页，失败则打开应用详情页；不弹强制权限对话框 | 任务要求；跳转失败有系统应用详情兜底 |
| D14 | 连接提醒、通知权限申请标记、Wi-Fi 权限申请标记存 `SharedPreferences`（文件名 `snnu_android_prefs`），不修改 `Shared` 的 `AppSettings` | 这些是 Android 平台专属偏好，避免改动共享结构 |
| D15 | 凭据保持现有 Keystore AES-GCM 加密方案，不改用 DataStore / EncryptedSharedPreferences，存储路径与别名不变 | 任务要求已加密保持不变，老用户升级不丢账号 |
| D16 | 调试版增加演示入口：`adb shell am start -n org.snnuautologin.prototype/.MainActivity --ez demo true`（仅 `Debug` 编译生效），使用假数据轮播各状态并屏蔽真实网络操作；Release 不包含该入口 | 没有校园网环境，避免触发真实认证；任务允许与 `--demo` 等价的预览数据模式 |
| D17 | 图标从 `C:\Users\pc\Downloads\android-icons.zip` 解压到 `docs/branding/android-icons/`，资源复制到 `Android/Resources/`；`store/play-store-icon-512.png` 复制到 `docs/branding/play-store-icon-512.png` | 任务指定的实际资源目录是 `Android/Resources/`，不是 Gradle 的 `app/src/main/res/` |
| D18 | 版本号统一到 2.1.0，Android `versionCode=20100`（2×10000+1×100+0，且大于原 20009）；macOS `CFBundleShortVersionString`/`CFBundleVersion` 由打包脚本从 `Windows/SNNUAutoLogin.csproj` 读取的 2.1.0 替换（2.1.0 相比 2.0.9 递增）；新增只读脚本 `tools/release/check_versions.py` 检查定义好的版本位置 | 任务要求的统一目标与检查方式；历史文档/更新日志旧版本条目不改 |

## 2. 阶段 1/2：界面重做与命名

（实施后补充）

## 3. 阶段 3/4：功能补全与图标替换

（实施后补充）

## 4. 阶段 5：版本号统一

（实施后补充）

## 5. 阶段 6：构建与验证

（实施后补充）

## 6. 改动文件清单

（实施后补充）

## 7. 需要用户回来后决定的事项

（实施后补充）
