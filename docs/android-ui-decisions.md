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
| D6 | 启动画面使用 AndroidX `core-splashscreen`（最终采用 `Xamarin.AndroidX.Core.SplashScreen` 1.0.1.17）与 `Theme.SNNUAutoLogin.Starting` 主题，图标取新自适应图标前景 | Android 12+ 原生支持，低版本由该 AndroidX 库兼容。NuGet 最新的 1.2.0.3 包只包含 `net9.0-android35`/`net10.0-android36`，在本项目 `net8.0-android34` 上还原报 NU1202；改用依赖集合与现有缓存完全一致的 1.0.1.17，构建通过 |
| D7 | 前台服务继续使用 `dataSync` 类型并保留 `FOREGROUND_SERVICE_DATA_SYNC` 权限，同时说明 Android 15 限制：当前 `targetSdk=34`，Android 15 的「禁止从 `BOOT_COMPLETED` 启动 dataSync 前台服务」限制针对 targetSdk 35+；若将来 targetSdk 升到 35，应改为 `specialUse` 或开机后降级为 WorkManager 定时检查 | 不新增 WorkManager 依赖，保持现有可用路径；本机可按当前 targetSdk 34 合法声明 |
| D8 | Android 13+ 读 SSID 权限改为 `NEARBY_WIFI_DEVICES`（`usesPermissionFlags="neverForLocation"`），Android 12 及以下保留 `ACCESS_FINE_LOCATION`；仅用户接触按 SSID 的连接规则时请求，拒绝后不区分 SSID 并在界面提示 | 符合 Android 13+ 权限要求，避免启动即申请权限 |
| D9 | 认证请求绑定 Wi-Fi 采用 `ConnectivityManager.BindProcessToNetwork(wifiNetwork)`（API 23+），在启动、网络变化及 Wi-Fi 回调时绑定当前 Wi-Fi 网络，无 Wi-Fi 时解绑；不修改 `Shared/` 中的 `PortalClient` | `PortalClient` 位于共享库且构造函数不开放 transport 注入，任务禁止改共享业务逻辑；进程级绑定可覆盖其内部所有新建连接，确保认证 HTTP 只走 Wi-Fi |
| D10 | 明文 HTTP 用 `network_security_config.xml` 仅放行认证门户 IP `202.117.144.205`；保留 `android:usesCleartextTraffic="true"` 仅因为 minSdk 23（Android 6）不支持 network security config，Android 7+ 该属性被配置覆盖 | Android 7+ 严格只放行门户主机，其他地址明文被禁止；Android 6 仍能登录校园网 |
| D11 | `MonitorService` 拆分为「运行状态」（低重要性常驻）与「连接提醒」（默认重要性，可在设置页关闭）两个渠道；常驻通知增加「重新连接」操作；掉线/认证失败时发送一次连接提醒 | 满足两个渠道和常驻操作要求，避免重复打扰 |
| D12 | 通知权限仅首次启动请求一次；用户拒绝后不重复弹窗，在设置页显示说明行和跳转系统通知设置的按钮 | 符合「拒绝后仍可用、不反复弹窗」要求 |
| D13 | Android 12+ 的「后台运行」引导优先尝试打开电池优化白名单（`ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`）；对小米/华为/荣耀/OPPO/vivo 尝试跳转厂商自启动管理页，失败则打开应用详情页；不弹强制权限对话框 | 任务要求；跳转失败有系统应用详情兜底 |
| D14 | 连接提醒、通知权限申请标记、Wi-Fi 权限申请标记存 `SharedPreferences`（文件名 `snnu_android_prefs`），不修改 `Shared` 的 `AppSettings` | 这些是 Android 平台专属偏好，避免改动共享结构 |
| D15 | 凭据保持现有 Keystore AES-GCM 加密方案，不改用 DataStore / EncryptedSharedPreferences，存储路径与别名不变 | 任务要求已加密保持不变，老用户升级不丢账号 |
| D16 | 调试版增加演示入口：`adb shell am start -n org.snnuautologin.prototype/.MainActivity --ez demo true`（仅 `Debug` 编译生效）。演示使用独立 `SnnuRuntime` 实例（不进入全局单例），不启动后台服务、不绑定进程网络、不读写真实设置/凭据/平台偏好、不发起认证与探测请求；每 2.5 秒在 5 种主页状态间自动轮换，演示日志/设备/出口/断开均可交互。Release 不包含该入口 | 没有校园网环境，避免触发真实认证；任务允许与 `--demo` 等价的预览数据模式，Android 没有桌面启动参数，用 Intent 布尔 extra 等价实现；独立实例保证演示路径不接触真实账号与磁盘 |
| D17 | 图标从 `C:\Users\pc\Downloads\android-icons.zip` 解压到 `docs/branding/android-icons/`，资源复制到 `Android/Resources/`；`store/play-store-icon-512.png` 复制到 `docs/branding/play-store-icon-512.png` 并从解压目录移除重复的 `store/` 文件 | 任务指定的实际资源目录是 `Android/Resources/`，不是 Gradle 的 `app/src/main/res/`；商店图标只保留 `docs/branding/` 顶层一份 |
| D18 | 版本号统一到 2.1.0，Android `versionCode=20100`（2×10000+1×100+0，且大于原 20009）；macOS `CFBundleShortVersionString`/`CFBundleVersion` 由打包脚本从 `Windows/SNNUAutoLogin.csproj` 读取的 2.1.0 替换（2.1.0 相比 2.0.9 递增）；新增只读脚本 `tools/release/check_versions.py` 检查定义好的版本位置 | 任务要求的统一目标与检查方式；历史文档/更新日志旧版本条目不改 |

## 2. 阶段 1/2：界面重做与命名

### 2.1 主题、配色与版式

- 主题仍基于 `Theme.Material3.DayNight.NoActionBar`；`MainActivity.OnCreate` 在 `SetContentView` 前调用 `DynamicColors.ApplyToActivityIfAvailable(this)`，Android 12+ 跟随系统 Material You 动态取色，Android 6–11 使用 `values/colors.xml` 与 `values-night/colors.xml` 中的品牌色板。
- 色板由种子色主色 `#1F6FD6`、次色 `#2BC4A0` 经 OKLab/LCH 生成浅色 36 个 `md_*` 颜色与深色 36 个 `md_*` 颜色，并映射到 `md_theme_light_*` / `md_theme_dark_*` 主题属性（浅色主色 `#005DC0`、次色 `#007051`、surface `#F8F9FF`；深色主色 `#A8C4FF`、次色 `#7ED7BC`、surface `#121319`）。界面控件只引用主题属性或 `md_*` 资源，不硬编码颜色。
- 去掉旧卡片样式 `WidgetSnnuAutoLoginCard`，新布局只用列表行、分区标题、分隔线与必要的表面容器（`colorSurfaceContainerLow`/`colorSurfaceContainerHighest`），没有渐变、装饰图形、emoji、多层圆角卡片和多余动画；仅使用 Material 3 组件（`MaterialToolbar`、`NavigationBarView`、`MaterialButton` Filled/Outlined/Text、`OutlinedBox` 输入框、`MaterialSwitch`、`MaterialAlertDialogBuilder`、`Snackbar`）。
- 边到边：`WindowCompat.SetDecorFitsSystemWindows(Window, false)`，根布局 `root` 通过 `WindowInsetsListener` 应用系统栏 insets 内边距；状态栏/导航栏图标深浅随 `Configuration.UiMode` 调整。
- 大屏适配：`Resources.Configuration.ScreenWidthDp >= 600` 时把 `page_host` 内三个页面宽度限制为 600dp 并水平居中，否则铺满；所有页面在 `NestedScrollView` 中滚动，字号与行高可随 200% 字体缩放扩展。
- 预测性返回：清单声明 `android:enableOnBackInvokedCallback="true"`；二级页由 `OnBackPressedDispatcher` + `OnBackPressedCallback` 接管，返回从「关于」到「设置」，在「设置」按返回回到「主页」，主页交由系统退出。
- 启动画面：`Theme.SNNUAutoLogin.Starting`（`Theme.SplashScreen` 父主题，背景 `@color/md_surface`，图标 `@mipmap/ic_launcher_foreground`，`postSplashScreenTheme=@style/Theme.SNNUAutoLogin`），清单 Activity 主题指向它，`OnCreate` 首行调用 `SplashScreen.InstallSplashScreen(this)`。

### 2.2 页面结构与功能落位

- 顶级页面只有两个：底部导航 `nav_menu.xml` 的「主页」「设置」；「关于」是设置页底部入口进入的二级页面，顶栏显示标题与返回箭头，二级页隐藏底部导航。采用 `MaterialToolbar` + `NavigationBarView`，未使用抽屉。
- 主页 `page_home.xml`：
  - 引导区仅在未保存账号时显示，含学号、密码（`password_toggle` 眼睛按钮）、出口下拉、错误提示与 Filled 主按钮「保存并连接」。
  - 状态区 `status_header` 含 32dp 状态图标（`ic_status_connected/connecting/offline/failed/unknown`）、标题、说明与语义色；覆盖已连接、正在认证/检测、需要验证码、未连接、未接入校园网、认证失败、准备就绪等状态。
  - 信息行「当前账号」「当前出口」「本机 IP」「已连接时长」「下次检查」在无值时不显示（`gone`），有值时显示，数值使用资源格式化。
  - 验证码面板在门户需要验证码时显示，含图片、说明、输入框（IME 完成可提交）、换一张、验证并登录按钮。
  - 操作按钮使用 Filled 主按钮与 TextButton：立即连接/重新登录/重新检测、刷新状态、断开本机（二次确认）。
  - 快捷设置区：账号行（去设置）、出口下拉（切换时二次确认是否立刻重连）、开机自动启动、掉线自动重连；都使用资源文案。
  - 在线设备、最近事件默认折叠，点击标题或展开/收起按钮（48dp 触摸目标、带 `contentDescription`）切换；在线设备展开后才读取，事件展开时渲染；设备项可下线、复制/清空日志通过 Snackbar 提示。
- 设置页 `page_settings.xml`：分为「账号与出口」「通用」「高级」三组，底部为「关于」入口。通用组含掉线自动重连、开机自动启动、锁屏时保持在线、连接提醒开关、通知权限被拒时的说明行与「打开设置」、后台运行引导行及说明；高级组以 `include layout="@layout/page_advanced"` 嵌入。
- 高级组（`page_advanced.xml`）：在线检查间隔滑块（4–120 秒，带当前秒数）、定时重新认证开关与间隔/单位（关闭时子项隐藏而不是置灰）、同时在线设备监测开关与设备数上限/上次检测/立即检测/网络连通性检测设置（关闭时子项隐藏）、连接规则列表与添加、上移/下移（文本按钮 + 无障碍说明）、编辑、删除、复制规则、粘贴同步；当前接入与匹配说明、SSID 权限不足提示行。
- 关于页 `page_about.xml`：应用图标、应用名、版本（来自 `PackageManager`，资源格式）、认证门户地址、源代码与问题反馈入口（GitHub/Gitee 外链）、PolyForm Noncommercial 1.0 + NO CLAUDE 许可说明、图标致谢（Microsoft Fluent System Icons 学士帽图标，MIT）与非官方声明；链接打开失败用 Snackbar 提示。

### 2.3 文案、命名与差异

- 全部界面文案进入 `Android/Resources/values/strings.xml`（302 条 `string`），不引入国际化框架；仅中文。布局 XML 中所有 `text/hint/contentDescription` 均为 `@string` 引用（品牌名 GitHub/Gitee 也已资源化）。
- C# 中保留的中文字面量只有两类：旧文件 `Android/AndroidCredentials.cs` 中未改动的内部日志/异常字符串（不直接面向界面），以及业务比较字符串 `"未认证"`（`MainActivity.Home.cs`）与 `"获取在线设备失败"`（`MainActivity.ConnectionSettings.cs`，用于识别共享后端 `DeviceGuardService` 返回的提示）。
- 直白命名：主界面使用 `MainActivity` partial 文件 `MainActivity.cs`、`MainActivity.Home.cs`、`MainActivity.Settings.cs`、`MainActivity.ConnectionSettings.cs`（原 `MainActivity.Advanced.cs` 重命名，`BindAdvanced`→`BindConnectionSettings`，`LoadAdvancedPage`→`LoadConnectionSettingsPage` 等）；布局文件名 `activity_main.xml`、`page_home.xml`、`page_settings.xml`、`page_advanced.xml`、`page_about.xml`、`item_device.xml`、`item_log.xml`、`item_rule.xml`、`dialog_rule.xml`；新增类 `AndroidPreferences`（平台偏好）与 `SnnuTileService`（磁贴服务）。没有使用 Premium/Fancy/Magic/Smart/Ultra/Hero/Glass/Aurora/Nova 或 Enhanced/Advanced/Modern/Manager/Helper/Util 后缀命名。
- 与 Windows 实际文案的差异（其余界面文案沿用 Windows，例如「先填一下校园网账号」「填好点下面的按钮，连上以后就不用管了。」「在线设备：尚未读取」「掉线、重连、失败会记录在这里」「按网络选账号」等）：

| 位置 | Windows 文案 | Android 文案 | 差异原因 |
| --- | --- | --- | --- |
| 设置分组名 | 自动连接与重连 | 通用 | 任务要求设置分三组「账号/通用/高级」 |
| 高级设置入口 | 顶级「高级设置」页 | 设置页内「高级」分组 | 顶级导航只保留主页与设置 |
| 锁屏保持说明 | 开启后阻止系统睡眠，关闭后息屏即暂停检测 | 开启后锁屏时保持唤醒并继续巡检；关闭后息屏暂停检查 | 贴合 Android 锁屏与巡检语义 |
| 托盘行为 | 关闭窗口时最小化到托盘 | 未提供 | Windows 桌面专有，不移植 |
| 密码查看 | 显示密码 | 输入框右侧眼睛图标（无文字） | Material 3 `OutlinedBox` 的标准密码切换样式 |
| 当前连接入口 | 当前连接入口 — | 当前连接入口 %d（端口） | 沿用旧 Android 端口显示，并资源化 |
| 规则回退说明 | 按从上到下顺序优先检索并连接可用 Wi-Fi；没命中任何规则时，用上面的默认账号。 | 按从上到下顺序优先使用可用网络；没命中任何规则时，用默认账号。 | Android 同时支持有线/无线并按可用网络匹配，文案缩短面向学生 |
| 图标致谢 | 图标来自 Microsoft Fluent System Icons | 图标来自 Microsoft Fluent System Icons 中的学士帽图标（MIT 许可） | 补充具体图标名与许可 |
| Android 专属新增文案 | 无对应 | 演示模式、通知渠道「运行状态」「连接提醒」及操作、磁贴「校园网」、桌面快捷方式、后台运行引导、通知权限/SSID 权限提示、连接规则校验与复制同步提示、连接提醒说明等 | Android 平台新增功能与权限提示 |

### 2.4 演示模式

- 仅 `Debug` 构建读取 `Intent` 的 `demo` 布尔 extra（`#if DEBUG`），通过 `SnnuRuntime.CreateDemo(this)` 创建不进全局单例的独立实例；构造时跳过 `Access.ApplyProcessNetworkBinding()`，`Store.Load()` 在 `persist=false` 下为空操作，`AndroidPreferences` 使用内存值；不启动 `MonitorService`、不注册网络回调、不申请通知/SSID 权限、不调用探测与认证。
- 演示主页使用假账号、假出口、假 IP `10.0.0.8`、2 小时 15 分、12 秒后等数据，隐藏首次引导卡片；每 2.5 秒在已连接/正在认证/未连接/未接入校园网/认证失败 5 个状态间轮换，点击「立即连接/刷新状态」可手动切换，「断开本机」弹出同样的二次确认并切换到离线状态，快捷出口切换只更新内存演示数据。
- 演示「在线设备」展示两条假设备，非本机条目可点击下线并从列表移除；演示「最近事件」包含 4 条演示日志（启动、已连接、设备更新、网络变化），展开后可复制或清空；设置页与高级页可操作但只写演示实例的内存（不写 `settings.json`、`secrets.json` 与 `SharedPreferences`），连通性探测按钮直接显示“网络正常”，连接规则当前接入显示虚构的 `SNNU-WiFi`。Release 构建不包含 `CreateDemo`，演示入口判断位于 `#if DEBUG` 内。

## 3. 阶段 3/4：功能补全与图标替换

### 3.1 前台服务、通知与网络

- `MonitorService` 保持 `dataSync` 前台服务类型，清单声明 `FOREGROUND_SERVICE` 与 `FOREGROUND_SERVICE_DATA_SYNC`；`OnCreate` 先创建通知渠道并 `StartForeground`，再启动运行时巡检。常驻通知为低重要性渠道「运行状态」（`monitor`），内容为当前状态与 IP，带「重新连接」（发送 `ActionReconnect` 给服务，重新绑定 Wi-Fi 并请求重新认证）与「退出后台」（`ActionStop`，暂停巡检并停止服务，下次打开应用恢复）操作，小图标统一为新 `@drawable/ic_stat_snnu`。
- 新增「连接提醒」渠道（`connection_alerts`，默认重要性）；从上一状态到当前状态发生「在线→掉线（且门户可达）」或首次进入认证失败时发一条可自动取消的连接提醒，受设置页「连接提醒」开关控制；Android 13+ 未授予通知权限时不发送。
- `POST_NOTIFICATIONS`：仅 Android 13+ 在首次启动时申请一次（`AndroidPreferences.NotificationAsked` 记录）；拒绝后不重复弹窗，设置页显示一行说明和「打开设置」按钮，跳转系统应用通知设置，失败或无该页面时打开应用详情。
- `NetworkCallback`：服务注册仅 Wi-Fi 传输类型的 `NetworkRequest`，`OnAvailable`/`OnLost` 通过主线程 `Handler` 做 2 秒防抖（重复事件重置计时），到时后重新绑定进程网络并调用 `SnnuRuntime.NetworkChanged()` 触发重新检测；服务销毁时注销回调。
- 认证流量走 Wi-Fi：`AndroidNetworkAccess.ApplyProcessNetworkBinding()` 在当前活动网络为 Wi-Fi 且非 VPN 时调用 `ConnectivityManager.BindProcessToNetwork(wifiNetwork)`，否则 `BindProcessToNetwork(null)`；在运行时初始化、前台服务启动/收到重新连接、网络变化和 Activity 恢复时调用。未修改 `Shared/` 的 `PortalClient` 与认证逻辑。
- 明文 HTTP：新增 `res/xml/network_security_config.xml`，`base-config cleartextTrafficPermitted="false"`，仅对门户 IP `202.117.144.205` 放行明文；清单 `android:networkSecurityConfig="@xml/network_security_config"`。因 `minSdk=23` 保留 `android:usesCleartextTraffic="true"` 作为 Android 6 的降级兼容（Android 7+ 由网络安全配置覆盖）。
- 开机自启动：保留 `RECEIVE_BOOT_COMPLETED` 与 `BootReceiver`（仅当 `AutoStart` 开启时启动前台服务，失败静默）。Android 15 对 `targetSdk 35+` 从开机广播启动 `dataSync` 前台服务的限制不适用于当前 `targetSdk=34`；已在 README 与决定中写明升级 targetSdk 时需改用 `specialUse` 或 WorkManager 降级。
- 后台运行引导：设置页「后台运行」行点击弹出说明性 `AlertDialog`（非强制权限弹窗），提供「去设置」「应用详情」「知道了」。去设置时按厂商先尝试跳转自启动管理页（小米/Redmi/POCO、华为/荣耀、OPPO/realme/一加、vivo/iQOO 的候选 Activity，失败逐个捕获异常继续）；否则若未在电池优化白名单，跳转 `ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`（清单声明 `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`）；再尝试 `ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS`；全部失败或异常时打开应用详情页。
- SSID 权限：`AndroidNetworkAccess.RequiredSsidPermission` 在 Android 13+ 返回 `NEARBY_WIFI_DEVICES`，以下返回 `ACCESS_FINE_LOCATION`；清单声明 `NEARBY_WIFI_DEVICES` 并带 `usesPermissionFlags="neverForLocation"`。仅当用户保存启用「无线（指定 SSID）」规则或在下拉中改选该类型时请求（`EnsureSsidPermission` 只询问一次，之后需 rationale 或不再询问），拒绝后 `Detect()` 返回 `SsidAccessDenied`/`SsidReliable=false`，按 SSID 规则回退为不区分名称，连接规则区显示一行提示 `rules_permission_hint`。所有操作仍可用，不因拒绝而卡住。
- 快捷设置磁贴：`SnnuTileService` 声明 `QS_TILE` intent-filter、`BIND_QUICK_SETTINGS_TILE` 权限、`ACTIVE_TILE` 元数据、标签 `@string/tile_label`（「校园网」）、图标 `ic_stat_snnu`；监听时读取运行时状态显示「校园网 · 已连接/未连接」，点击启动 `MonitorService` 的 `ActionReconnect` 触发重新登录并刷新磁贴；状态变化时前台服务调用 `TileService.RequestListeningState` 请求刷新。
- 桌面快捷方式：`res/xml/shortcuts.xml` 定义静态快捷方式「立即连接」（短/长标签均为「立即连接」），Intent action `org.snnuautologin.action.CONNECT`、显式目标 `org.snnuautologin.prototype.MainActivity`（与 `[Activity(Name=...)]` 一致）；`MainActivity.OnCreate/OnNewIntent` 检测后切到主页并执行连接。
- 凭据存储：检查 `AndroidCredentials` 已使用 AndroidKeyStore 中 AES-GCM 密钥加密密码与规则密码，磁盘为 `base64(iv).base64(ciphertext)`，无明文；按任务要求保持存储格式与别名不变，不引入 EncryptedSharedPreferences，老用户升级不丢账号。
- 中文字符串全部在 `strings.xml`，不使用国际化资源限定符。

### 3.2 系统版本降级说明

| 能力 | 高版本行为 | 低版本降级 |
| --- | --- | --- |
| Material You 动态取色 | Android 12+ 调用 `DynamicColors` | Android 6–11 使用品牌色板 |
| 启动画面 | Android 12+ 原生 SplashScreen | AndroidX `core-splashscreen` 兼容到 minSdk 23 |
| 通知权限 | Android 13+ 运行时申请一次，拒绝后设置页提示 | Android 12 及以下不申请，直接显示通知 |
| 通知渠道 | Android 8+ 创建两个渠道 | Android 6–7 使用无渠道 `Notification.Builder` |
| 通知设置跳转 | Android 8+ `ACTION_APP_NOTIFICATION_SETTINGS` | 低版本或失败时跳应用详情 |
| 快捷设置磁贴 | Android 7.0+（API 24）可用 | API 23 不显示磁贴，类以 `[SupportedOSPlatform("android24.0")]` 标注，系统不会加载 |
| SSID 权限 | Android 13+ `NEARBY_WIFI_DEVICES` | Android 6–12 使用 `ACCESS_FINE_LOCATION` |
| network_security_config | Android 7+ 仅放行门户 IP 明文 | Android 6 由 `usesCleartextTraffic="true"` 兼容 |
| 预测性返回回调 | Android 13+ 系统支持 | 低版本走 `OnBackPressedDispatcher` 普通返回 |
| 前台服务类型 | Android 14+ 必须声明 | 低版本忽略 `foregroundServiceType`，`StartForegroundService` 在 Android 8+ 使用、低版本用 `StartService` |
| 进程网络绑定 | API 23+ 全部支持 | 本项目 minSdk 23，无更低版本 |

### 3.3 功能对照表最终状态

| 功能 | 最终状态 |
| --- | --- |
| 主页状态区（5 状态、图标、语义色） | 已完成，文案全部资源化 |
| 信息行（无值隐藏） | 已完成，IP/时长/倒计时按状态显示 |
| 主按钮、刷新状态、断开本机 | 已完成，Filled/Text 按钮与二次确认 |
| 图形验证码 | 已完成，输入框与提交/刷新可用 |
| 快捷设置（账号、出口、开机自启、掉线重连） | 已完成，出口切换有确认 |
| 在线设备（默认折叠、下线、错误重试） | 已完成 |
| 最近事件（默认折叠、复制、清空） | 已完成，提示改为 Snackbar |
| 设置「账号与出口」 | 已完成 |
| 设置「通用」（自启、重连、锁屏保持） | 已完成 |
| 设置「高级」（检查间隔、定时重新认证、同时在线监测、连通性检测、连接规则） | 已完成并合并进设置页，子项随开关隐藏 |
| 关于二级页（版本、门户、源码、反馈、许可、图标致谢） | 已完成 |
| 连接提醒通知与开关 | 新增完成（渠道、通知、设置行） |
| 通知权限仅首次申请与设置页提示 | 已完成 |
| 后台运行引导（电池优化、国产系统自启动） | 新增完成，失败回退应用详情 |
| SSID 权限与拒绝回退提示 | 已完成 |
| 快捷设置磁贴「校园网」 | 新增完成 |
| 桌面快捷方式「立即连接」 | 新增完成 |
| 凭据加密检查 | 已是 Keystore AES-GCM，保持不改 |
| Windows 托盘、窗口置顶、检查更新、hosts 还原 | Windows 专有，不移植（不适用） |
| 后端不支持而跳过的功能 | 无；本任务所需共享后端接口（门户、设备、监测、连通性、连接规则、SSID）均已支持 |

### 3.4 图标替换

- 从 `C:\Users\pc\Downloads\android-icons.zip` 解压到 `docs/branding/android-icons/`（保留 `preview.png` 与 `res/`；原 `store/play-store-icon-512.png` 已移到 `docs/branding/play-store-icon-512.png`，解压目录内重复的 `store/` 已删除），再把 `res/` 下各密度资源复制进 `Android/Resources/`：覆盖旧 `mipmap-*/ic_launcher.png`，新增 `mipmap-anydpi-v26/ic_launcher.xml` 与 `ic_launcher_round.xml`（自适应图标，含 `monochrome`）、`mipmap-*/ic_launcher_round.png`、`ic_launcher_foreground.png`、`ic_launcher_monochrome.png`、`drawable-*/ic_stat_snnu.png` 通知/磁贴小图标、`drawable/ic_launcher_background.xml`、`values/ic_launcher_colors.xml`（`ic_launcher_background` 色 #F2F6FC）。
- 清单使用 `android:icon="@mipmap/ic_launcher"`、`android:roundIcon="@mipmap/ic_launcher_round"`；通知与磁贴小图标统一使用 `@drawable/ic_stat_snnu`；启动画面图标使用 `@mipmap/ic_launcher_foreground`。
- 删除旧通知图标 `drawable/ic_stat_notify.xml`，并删除改版后无引用的旧绘制图标 `drawable/ic_info.xml`、`drawable/ic_tune.xml`（导航仍使用的 `ic_home.xml`、`ic_settings.xml` 保留）；全仓源码与资源中已无旧图标引用。
- `store/play-store-icon-512.png` 只保留在 `docs/branding/play-store-icon-512.png`，不放入 `Android/Resources/`。未重新设计、改色或调整安全区。

## 4. 阶段 5：版本号统一

- 全仓版本号统一为 `2.1.0`，Android `ApplicationDisplayVersion=2.1.0`、`ApplicationVersion=20100`（versionCode 规则 主×10000+次×100+修订 = 2×10000+1×100+0，大于原 `2.1.0` 之前的 20009）；`Windows/SNNUAutoLogin.csproj`（`Version`/`FileVersion`/`AssemblyVersion` = 2.1.0 / 2.1.0.0）、`installer/SNNUAutoLogin.iss`（AppVer 2.1.0 / AppVerFull 2.1.0.0）、`Mac/Agent/SNNUAutoLogin.Mac.Agent.csproj`、`Linux/DesktopGtk/snnuautologin_desktop/__init__.py`、`Linux/README.md` 安装示例、`Linux/packaging/cn.edu.snnu.SNNUAutoLogin.metainfo.xml`（`<release version="2.1.0" date="2026-12-18">`，日期与 `date +%F` 结果一致；该条目此前已存在且版本/日期正确，本次核对未重复新增）、`.github/workflows/android.yml`、`beta_packages.yml`、`linux.yml` 示例、`tools/release/release_publish.py`、`sync_to_gitee.py` 示例均已为 2.1.0；macOS 构建脚本 `Mac/packaging/Info.plist` 保留 `__VERSION__` 占位，由 `build_app.sh` 从 Windows csproj 读取后替换为 2.1.0（`CFBundleShortVersionString` 与 `CFBundleVersion` 均由 2.0.9 递增到 2.1.0）。根 `README.md` 版本徽章为 GitHub Releases 动态徽章，无硬编码版本号，无需修改；历史文档、更新日志与旧 Release 记录未改。
- 新增只读检查脚本 `tools/release/check_versions.py`：读取 `Windows/SNNUAutoLogin.csproj` 的 `<Version>` 作为基准，检查 Windows csproj、安装包 iss、Mac Agent csproj、Mac Info.plist 占位、Linux `__version__` 与 README 示例、metainfo 最新 release、Android `ApplicationDisplayVersion` 与 `ApplicationVersion`（按规则计算 versionCode），共 15 项；只打印结果与不一致项，不修改任何文件，全部一致退出码 0，否则退出码 1。本次运行结果：`基准版本 2.1.0（versionCode 20100）：15 项检查，0 项不一致`。
- 说明：`tools/release/fetch_release_assets.py`、`tools/release/sync_to_gitee.py` 中把发布/同步的 tag 前缀从 `2.0.` 扩展为 `("2.0.", "2.1.")` 的改动在工作区中此前已存在，属于 2.1.0 版本配套改动，本次一并纳入阶段 5 提交；未修改 `Shared/`、`Windows/`、`Linux/`、`Mac/` 的业务逻辑。

## 5. 阶段 6：构建与验证

### 5.1 构建

- 本机使用 `android-toolchain` 中的 .NET 8.0.426（android workload 34.0.43）、Android SDK（platform 34、build-tools 34.0.0）、JDK 17.0.21.1，执行：
  `dotnet build Android/SnnuAndroid.csproj -c Debug -p:AndroidSdkDirectory=... -p:JavaSdkDirectory=...` 与 `... -c Release ...`。
- 结果：Debug 构建 0 警告 0 错误，Release 构建 0 警告 0 错误；生成 `Android/bin/Debug/net8.0-android/org.snnuautologin.prototype-Signed.apk`（17 MB）与 `Android/bin/Release/net8.0-android/org.snnuautologin.prototype-Signed.apk`（20 MB）。新增的 `Xamarin.AndroidX.Core.SplashScreen` 1.0.1.17 还原成功（1.2.0.3 因只支持 net9/net10 报 NU1202，已改用 1.0.1.17）。阶段 7 演示隔离与收尾改动后重新编译 Debug/Release 均为 0 警告 0 错误。
- 构建为静态编译与打包验证；未运行 `dotnet publish` 的 CI 参数变体，未运行模拟器或真机。

### 5.2 静态检查

- XML 合法性：解析 `Android/Resources/**/*.xml` 与 `Android/Properties/AndroidManifest.xml` 共 29 个文件，全部通过。
- 资源引用：脚本检查所有 XML 中 `@string/@drawable/@mipmap/@color/@layout/@xml/@style/@menu` 引用，缺失 0 项（Material 3 内置样式与库资源放行）；`strings.xml` 302 条、无重复、无未使用；布局与非字符串资源 XML 中无硬编码中文（已把 GitHub/Gitee 按钮文案迁入 `strings.xml`）；C# 中无新增硬编码界面中文（仅剩 `AndroidCredentials.cs` 旧内部日志/异常字符串与两处后端消息比较）。
- 组件与权限（合并后 Manifest 实际检查）：包含 `BootReceiver`（`BOOT_COMPLETED`）、`MainActivity`（LAUNCHER、`android.app.shortcuts` 元数据、`enableOnBackInvokedCallback=true`、`networkSecurityConfig`、`icon`/`roundIcon`）、`MonitorService`（`foregroundServiceType=dataSync`、`exported=false`）、`SnnuTileService`（`BIND_QUICK_SETTINGS_TILE`、`QS_TILE`、`ACTIVE_TILE`）；权限含 `INTERNET`、`ACCESS_NETWORK_STATE`、`ACCESS_WIFI_STATE`、`ACCESS_FINE_LOCATION`、`NEARBY_WIFI_DEVICES`（`neverForLocation`）、`RECEIVE_BOOT_COMPLETED`、`FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_DATA_SYNC`、`POST_NOTIFICATIONS`、`WAKE_LOCK`、`REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`。版本合并结果 `versionCode=20100`、`versionName=2.1.0`、`targetSdk=34`、`minSdk=23`。
- 旧图标与旧文件：`ic_stat_notify.xml`、`ic_info.xml`、`ic_tune.xml` 已删除，源码/资源无残留引用；所有 `shortcuts.xml` 中 `targetClass` 与合并清单 Activity 名 `org.snnuautologin.prototype.MainActivity` 一致。
- 演示模式改用独立实例，`persist=false` 下 `AndroidCredentials` 不读写 `settings.json`/`secrets.json` 与 Keystore、`AndroidPreferences` 不访问 `SharedPreferences`，`RefreshRulesUi`/`ProbeNowAsync`/`EnsureSsidPermission`/`NotifyNetworkChanged` 在演示模式均有跳过分支；`grep` 确认 `MainActivity` 演示初始化与 `SnnuRuntime.CreateDemo` 仅位于 `#if DEBUG` 内。
- 演示模式、快捷方式 Intent 与组件声明均为编译与 Manifest 层面验证；`tools/release/check_versions.py` 运行 15 项全部一致。

### 5.3 未实际运行验证项

- 本机没有 Android 模拟器或真机，未安装 APK、未实际启动界面：以下均未做运行时验证：启动画面显示、边到边 insets、深色模式与 Android 12+ 动态取色、600dp 平板/横屏居中、200% 字体缩放、TalkBack 朗读与焦点顺序、预测性返回手势、页面切换与折叠展开、Snackbar 与对话框交互、验证码显示与提交。
- 未连接校园网、未触发真实门户认证：未验证 `bindProcessToNetwork` 在 Wi-Fi 无外网/移动数据同时开启时的实际路由、2 秒防抖后的重新检测、连接提醒通知的实际送达、门户明文放行与 `network_security_config` 在 Android 6/7+ 的实际行为、SSID 读取在 Android 13+ 与 12 以下的授权流程。
- 未实际验证 Android 13+ 通知权限系统弹窗与拒绝后设置页跳转、`POST_NOTIFICATIONS` 权限状态、快捷设置磁贴的添加/点击/刷新、桌面长按快捷方式、开机自启动、厂商自启动页面跳转与电池优化白名单、锁屏保持唤醒、Android 15 限制说明对应的未来 targetSdk 升级。
- 未实际跑 GitHub Actions 工作流、未执行 `dotnet publish`、未实机验证安装覆盖升级与老用户凭据沿用；未运行 `tests/` 下的共享测试项目（本次未修改 `Shared/`）。

## 6. 改动文件清单

按阶段列出本次任务实际改动的文件（阶段 0 已提交 `d0a1052`）：

**阶段 1/2（界面重做、主题、文案、命名）**
- `Android/MainActivity.cs`、`Android/MainActivity.Home.cs`、`Android/MainActivity.Settings.cs`、`Android/MainActivity.Advanced.cs`（重命名为 `Android/MainActivity.ConnectionSettings.cs`）、`Android/SnnuRuntime.cs`
- `Android/Resources/layout/activity_main.xml`、`page_home.xml`、`page_settings.xml`、`page_advanced.xml`、`page_about.xml`、`dialog_rule.xml`、`item_device.xml`、`item_log.xml`、`item_rule.xml`
- `Android/Resources/menu/nav_menu.xml`
- `Android/Resources/values/strings.xml`、`values/themes.xml`、`values/colors.xml`、`values-night/colors.xml`
- `Android/Resources/drawable/ic_status_connected.xml`、`ic_status_connecting.xml`、`ic_status_offline.xml`、`ic_status_failed.xml`、`ic_status_unknown.xml`、`ic_arrow_back.xml`
- `Android/SnnuAndroid.csproj`（添加 `Xamarin.AndroidX.Core.SplashScreen` 1.0.1.17 引用；版本行同时属于版本统一）

**阶段 3（功能补全）**
- `Android/MonitorService.cs`、`Android/SnnuTileService.cs`（新增）、`Android/AndroidNetworkAccess.cs`、`Android/AndroidPreferences.cs`（新增）
- `Android/Properties/AndroidManifest.xml`
- `Android/Resources/xml/network_security_config.xml`（新增）、`Android/Resources/xml/shortcuts.xml`（新增）
- 说明：`Android/MainActivity.cs`、`Android/SnnuRuntime.cs` 中与通知/磁贴/快捷方式/权限/演示模式相关的改动与界面改动位于同一文件，已随阶段 1/2 提交一并提交。

**阶段 4（图标替换）**
- 修改：`Android/Resources/mipmap-{mdpi,hdpi,xhdpi,xxhdpi,xxxhdpi}/ic_launcher.png`
- 新增：`Android/Resources/mipmap-{mdpi,hdpi,xhdpi,xxhdpi,xxxhdpi}/{ic_launcher_round,ic_launcher_foreground,ic_launcher_monochrome}.png`、`Android/Resources/mipmap-anydpi-v26/{ic_launcher,ic_launcher_round}.xml`、`Android/Resources/drawable-{mdpi,hdpi,xhdpi,xxhdpi,xxxhdpi}/ic_stat_snnu.png`、`Android/Resources/drawable/ic_launcher_background.xml`、`Android/Resources/values/ic_launcher_colors.xml`
- 删除：`Android/Resources/drawable/ic_stat_notify.xml`、`Android/Resources/drawable/ic_info.xml`、`Android/Resources/drawable/ic_tune.xml`（改版后无引用）
- 文档/品牌资产：`docs/branding/android-icons/**`（解压产物的 `preview.png` 与 `res/`）、`docs/branding/play-store-icon-512.png`（`store/` 重复文件已在阶段 7 删除）

**阶段 5（版本号统一）**
- `Windows/SNNUAutoLogin.csproj`、`installer/SNNUAutoLogin.iss`、`Mac/Agent/SNNUAutoLogin.Mac.Agent.csproj`
- `Linux/DesktopGtk/snnuautologin_desktop/__init__.py`、`Linux/README.md`
- `.github/workflows/android.yml`、`.github/workflows/beta_packages.yml`、`.github/workflows/linux.yml`
- `tools/release/release_publish.py`、`tools/release/sync_to_gitee.py`、`tools/release/fetch_release_assets.py`
- `tools/release/check_versions.py`（新增只读检查脚本）
- `Android/SnnuAndroid.csproj`（`ApplicationDisplayVersion` 2.1.0 / `ApplicationVersion` 20100，与 SplashScreen 引用同文件，已随阶段 1/2 提交）

**阶段 7（原待决定事项按最优解收尾）**
- `Android/AndroidCredentials.cs`（可选 `persist`，演示不读写文件与 Keystore）
- `Android/AndroidPreferences.cs`（可选 `persist`，演示用内存值）
- `Android/SnnuRuntime.cs`（`CreateDemo` 独立实例、`DemoMode` 只读、演示跳过网络绑定/启动/事件）
- `Android/MainActivity.cs`（演示初始化、演示模式不申请 SSID 权限）
- `Android/MainActivity.Home.cs`（演示设置加载、演示日志/设备/状态切换、断开与出口交互）
- `Android/MainActivity.Settings.cs`（厂商自启动候选扩充）
- `Android/MainActivity.ConnectionSettings.cs`（演示不探测、不读真实接入、不触发监测）
- `Android/MonitorService.cs`（连接提醒策略注释）
- `Android/Resources/values/strings.xml`（新增 3 条演示字符串）
- 删除：`docs/branding/android-icons/store/play-store-icon-512.png`

**文档与说明**
- `Android/README.md`（功能、权限、演示模式说明更新）
- `docs/android-ui-decisions.md`（本文件）

**未纳入提交的既有无关改动**
- 工作区中 `Mac/App/Sources/SNNUAutoLoginMac/**` 的 SwiftUI 重写、`Mac/App` 下新增/删除文件、`docs/design/macos-ui-spec.md`、`.github/workflows/macos-ui.yml` 属于既有 macOS 任务改动，本次未改动也未提交。

## 7. 原待决定事项的最优解与执行结果

原 §7 的 9 项待决定事项已按“保守、低风险、贴合当前工具链”的原则全部按最优解处理：

| 原事项 | 最终处理 | 理由 |
| --- | --- | --- |
| 1 演示模式入口与演示数据 | 保留 `--ez demo true`（仅 Debug）；改为独立 `SnnuRuntime.CreateDemo` 实例，不读写真实数据与偏好、不绑定网络、不申请权限；补全演示日志（可复制/清空）、演示设备可下线、演示断开二次确认、快捷出口切换、演示规则接入 `SNNU-WiFi` | 让界面预览完整可交互，同时彻底隔离真实账号、磁盘文件与网络 |
| 2 SplashScreen 依赖版本 | 保持 `1.0.1.17` | 与 `net8.0-android34` 及现有依赖缓存兼容；升级 .NET 9/10 时再评估 1.2.x |
| 3 targetSdk 35+ 前台服务限制 | 保持 `targetSdk=34`、`dataSync` 与开机启动；文档与 README 记录升到 35+ 时改 `specialUse` 或降级 WorkManager | 当前不受 Android 15 限制，不提前引入新依赖 |
| 4 厂商自启动入口 | 补充华为 ProtectActivity、ColorOS/oplus 的 startupapp、`com.oppo.safe`、一加旧版 ChainLaunch 候选；仍逐个捕获异常并回退电池优化/应用详情 | 提高命中率且失败有兜底 |
| 5 连接提醒触发策略 | 保持「在线→掉线（门户可达）」或「进入认证失败」提醒一次，并在代码中加注释 | 避免巡检重复失败反复打扰；常驻通知已含「重新连接」「退出后台」 |
| 6 两处后端中文消息比较 | 保持并加注释，不改 `Shared/` | 任务禁止改共享业务逻辑，风险已记录 |
| 7 商店图标重复文件 | 删除 `docs/branding/android-icons/store/`，只保留 `docs/branding/play-store-icon-512.png` | `docs/branding/` 只留一份商店图标，避免重复 |
| 8 版本配套脚本改动 | 保留已随阶段 5 提交的 `fetch_release_assets.py` / `sync_to_gitee.py` 的 `2.1.x` 前缀 | 与 2.1.0 版本体系一致 |
| 9 导航图标精简 | 保留仍在 `nav_menu.xml` 使用的 `ic_home.xml`、`ic_settings.xml`；其余无引用图标已删 | 当前导航图标均在使用，无需改动 |

仍需用户回来后真机确认的验证项（不属于待决策，代码已按最优解完成）：

1. 演示模式在真机上的观感与交互（2.5 秒轮换、演示日志复制/清空、设备下线、断开确认、出口切换、深色模式与动态取色）。
2. 厂商自启动页面在小米/华为/OPPO/vivo 真机的实际命中情况（已覆盖多候选，失败回退电池优化或应用详情）。
3. §5.3 列出的其余未实机验证项（启动画面、边到边、200% 字体、TalkBack、预测性返回、通知权限、连接提醒、磁贴、快捷方式、开机自启、SSID 权限、Wi-Fi 进程绑定与门户认证等）。
