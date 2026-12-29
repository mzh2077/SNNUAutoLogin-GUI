# Windows 端 Rust 重构实验（Rust + GPUI）

这个目录只存在于分支 `experiment/windows-rust`，用来验证「把 Windows 客户端用 Rust 重写」这件事靠不靠谱。技术选型照着最近热度很高的 Arke（文件管理器）和 Argus（任务管理器）来：**Rust + GPUI**（Zed 编辑器的 GPU 渲染界面框架，D3D11 后端）。

主干代码（`Windows/` 下的 WinUI 3 版）没有任何改动。

![运行截图](../../docs/screenshots/rust-experiment.png)

## 现在能做什么

已经实际跑通并验证过的：

- **原生窗口 + 中文界面**：GPUI 0.3.0 + D3D11，字体用系统的 Microsoft YaHei UI，界面按原版 WinUI 3 还原（见下），窗口 520×680，最小 420×560。
- **直接复用 Windows 版的配置**：读 `%LOCALAPPDATA%\SNNUAutoLogin\settings.json`（账号、出口、巡检间隔、默认端口、自动重连）。
- **直接复用已保存的密码**：读 `secrets.json` 里的 `Global` 密文，用 DPAPI（`CryptUnprotectData`，熵 `SNNU.AutoLogin.v1`）解密，跟正式版共用同一份凭据，不复制不重填。
- **当前 Wi-Fi SSID**：走 `wlanapi`（`WlanOpenHandle` / `WlanEnumInterfaces` / `WlanQueryInterface`），实测读到 `SNNU`。
- **门户协议**（移植自 `Shared/Services/PortalClient.cs`）：
  - 端口发现：GET `http://202.117.144.205/`，从返回的 JS 里解析服务端临时分配的端口（实测在 8601 / 8602 / 8605 / 8609 之间变）
  - 在线检测：`userstatus.jsp`，GB18030 解码，解析「当前登录账号 / 当前IP / 登录时间」
  - 登录：GET `/snnuportal/login` 解析 form action、隐藏域、密码框、验证码字段，POST `account` / `password` / `yys`（支持账号带 `@mobile` 之类的后缀）；遇到验证码字段就停下并提示，不会硬提交
  - 错误提取：`alert(...)` 和常见的「密码错误 / 已欠费 / 被锁定」等文案
- **巡检 + 自动重连**：每 `CheckIntervalSeconds` 秒探测一次；处于「门户可达但未认证」且 `AutoReconnect` 开着时自动提交登录；连续失败 3 次或遇到验证码就暂停，等用户手动处理；两次自动尝试至少间隔 60 秒。
- **原版 WinUI 界面还原**：标题栏 / 左侧导航 / 主页状态卡 / 快捷设置 / 在线设备 / 最近事件 / 设置页 / 高级设置页 / 关于页 / 导航抽屉 / 下拉菜单 / 更多菜单 / InfoBar，逐项对照 `Windows/MainWindow/MainWindow.xaml` 的版式、色板和字号重画（见下节）。
- **`--selftest`**：不开窗口跑一遍读配置、DPAPI 解密、读 SSID、端口发现、在线检测，方便排查。

## 界面里只是占位的部分

下面这些在原版里是能用的，实验版只画了界面、点了会弹「实验版暂未接入」的提示（或仅改本次运行）：

- 设置页的**账号 / 密码**行是只读展示（学号、密码掩码），未接入 GPUI 输入框；账号密码仍来自原版配置。
- 验证码图片显示与输入（`FetchCaptchaAsync` 那部分）——遇到验证码只提示并暂停自动重连。
- 开机自动启动、锁屏时保持在线、关闭窗口时最小化到托盘（开关可拨动，但只改内存状态，重启还原；「开机自启动」「锁屏」「托盘」三个开关点了弹 InfoBar）。
- 「…」更多菜单里的「断开本机连接」、「在线设备」的刷新、设备数守卫、断网自动换 Wi-Fi、定时重新认证、网络连通性检测设置。
- 高级设置里规则编辑、Wi-Fi 切换这些原版完整能力。

## 还没做的（真重构时必须补）

- 账号 / 密码**输入框**：GPUI 核心库没有现成输入框组件，要么接 `gpui-component` / `gpui-kit`（Argus 用的那套），要么自己实现 `EntityInputHandler`。这个 demo 直接读现成配置，所以没做。
- 验证码图片显示与输入（`FetchCaptchaAsync` 那部分）。
- 托盘图标和托盘菜单、最小化到托盘、关闭到托盘；当前「关窗口 = 退出」。
- 开机自启、单实例、退出时清理。
- 锁屏保持（`SessionGuard` / `StayAwake`）、息屏暂停巡检。
- 设备数守卫、在线设备列表、强制下线、断开连接。
- Windows 断网自动换 Wi-Fi、连接规则（不同 Wi-Fi / 有线切不同账号和出口）、多凭据。
- 安装包、自动更新、多语言、日志文件。

## 构建与运行

```bash
cd experiments/windows-rust
cargo build            # debug
cargo run              # 打开窗口
cargo build --release  # release
cargo test             # portal 解析的 6 个单元测试
./target/release/snnuautologin-rs.exe --selftest
```

### 本机环境（没有 Visual Studio、不是管理员）

这台机器没装 Visual Studio / Windows SDK，也不是管理员，装不了 MSVC 工具链。所以走的是 **`x86_64-pc-windows-gnu`**（rustup 用户目录安装，免管理员）+ rsproxy 镜像。踩到的坑和绕法：

1. **没有 `as.exe`**：rustup 自带的 `dlltool.exe`（生成 raw-dylib 导入库用）会去调 `as.exe`，GNU 工具链里只有 `ld` 没有 `as`。把 MSYS2 `binutils` 里的 `as.exe`、`dlltool.exe` 需要的 DLL（`libintl-8.dll`、`libzstd.dll`、`libiconv-2.dll`、`libz-1.dll`）拷到
   `%USERPROFILE%\.rustup\toolchains\stable-x86_64-pc-windows-gnu\lib\rustlib\x86_64-pc-windows-gnu\bin\self-contained\`，
   编译时再把这个目录加进 `PATH`。
2. **GPUI 的 `windows-manifest` 特性需要 `rc.exe`**：GNU 工具链没有。做法是关掉 gpui 默认特性、直接依赖 `gpui_platform_windows`（`features = ["d3d11"]`），应用清单用 MSYS2 `windres` 单独编译成 `resources/manifest.o` 再由 `build.rs` 链进 exe。清单里开了 Common Controls v6 和 PerMonitorV2 DPI——没有它 `comctl32.dll` 会加载成 v5，缺 `TaskDialogIndirect`，启动直接 `STATUS_ENTRYPOINT_NOT_FOUND`（0xC0000139）。
3. **D3D11 着色器要 `fxc.exe`**：在 Windows 上 `gpui_renderer_d3d11` 的 `build.rs` 会调 `fxc.exe`（Windows SDK 自带）。这里用系统自带的 `d3dcompiler_47.dll` 的 `D3DCompile` 按同样入口点/profile 预编译了 16 个 `.cso` 放在 `shaders/`，`.cargo/config.toml` 里用 `GPUI_SHADERS_DIR` 指给它。重新生成：
   `python tools/compile_gpui_shaders.py <cargo缓存里的 gpui_renderer_d3d11-0.3.0 目录>`（需要能 `ctypes.WinDLL("d3dcompiler_47.dll")` 的 Python，Windows 自带）。
4. **crates.io 直连不稳**：`~/.cargo/config.toml` 换成了 `sparse+https://rsproxy.cn/index/`。

> 有 MSVC 工具链（VS Build Tools 或 VS 的 C++ 桌面工作负载）的机器不需要上面这些绕法，按常规 `cargo build` 即可，只是 `GPUI_SHADERS_DIR` 那步可以省掉、改回默认特性。

## 实测数据（本机：Ultra 7 251HX / 15.7 GB / Win11，-j4）

| 项目 | 结果 |
| --- | --- |
| 首次 debug 构建（含下载依赖，累计编译时间） | 约 4 分钟 |
| release 构建（增量编译依赖，已下完） | 2 分 30 秒 |
| release exe 大小 | 40.9 MB（40,961,715 字节，含两个 PNG 图标资源）；`strip` 后 29.8 MB（还没加 LTO） |
| debug exe 大小 | 438 MB（调试信息，别当真） |
| 运行时内存（启动并显示在线状态，5 秒后） | 工作集 76.4 MB，私有 85.1 MB |
| 冷启动到窗口可见 | 约 0.22 秒 |
| 启动到首次门户检测出结果 | 约 0.25–0.28 秒（3 次） |
| 点「重新登录」（本机已在线时） | 日志正确提示「门户显示本机已在线，没有重复提交账号密码」 |
| 点「…」菜单 →「刷新状态」/「重新读取配置」 | 重跑探测 / 重读 settings.json 并重新 DPAPI 解密，顶部弹出对应 InfoBar |
| 点「掉线自动重连」开关 | 关→开切换，状态卡副标题在「校园网正常」和「校园网正常，正在自动保持在线」间同步变化 |
| 点未接入的功能（如「开机自动启动」） | 顶部弹出 InfoBar「实验版暂未接入「开机自动启动」…」，点 × 可关闭 |
| 点系统关闭按钮（WM_CLOSE / 标题栏 ×） | 正常退出，无残留进程 |

验收方式：`--selftest` 输出、`cargo test`（6/6 通过）、真实鼠标点击逐页截图（主页 / 更多菜单 / 出口下拉 / 设置 / 高级设置 / 关于 / 导航抽屉 / 开关 / InfoBar），版式与 `docs/screenshots/main-light.png` 等原版截图逐项比对。

## 界面是怎么还原的

上一版是随手拼的「卡片 + 按钮」风格，这一版整体重写成了原版 WinUI 3 的样子：

- **窗口框架**：`TitlebarOptions { appears_transparent: true }` 隐藏系统标题栏，自己画 32px 标题栏（16px 应用图标 + 12px 半粗标题，右侧 46px 宽的最小化 / 最大化 / 关闭按钮，用 `WindowControlArea` 保留系统拖拽、双击最大化与贴边行为）。默认 520×680、最小 420×560，跟原版 `MainWindow.xaml.cs` 一致。
- **版式**：左侧 48px 紧凑导航（汉堡菜单 / 主页 / 设置 / 高级设置 / 底部关于；选中项 3×16px 强调色指示条 + `#EAEAEA` 圆角底）；右侧 `#F9F9F9` 面板（1px `#E5E5E5` 描边、左上圆角 8）；页面内容单列 `max_w(640)` 居中，内边距 16/12/16/16。
- **色板与字号**：`#F3F3F3` 底、`#FDFDFD` 卡片 + `#EAEAEA` 边、`#1A1A1A / #5C5C5C / #8A8A8A` 三级文字、`#0067C0` 强调色、`#0F7B0F / #9D5D00 / #C42B1C` 状态色；28px 页面标题、14px 分组标题 / 行标题、12px 说明与标签、18px 状态标题，都是对照原版 XAML 的 `FontSize` / `Margin` 抄的。
- **图标**：正文用 `Microsoft YaHei UI`，图标用 `Segoe Fluent Icons`（跟原版 `FontIcon` 同一套码位，比如主页 `E80F`、设置 `E713`、高级设置 `E9E9`、关于 `E946`）。应用图标和「关于」页的大图标直接用了 `Windows/Assets` 里的原图。
- **控件都是重新实现的**：设置卡（68px 高、左 20px 图标 + 标题/说明 + 右侧控件）、42px 胶囊开关、下拉框与浮层菜单（`anchored()` + 阴影 + 当前项高亮）、Expander 折叠卡（在线设备 / 最近事件）、InfoBar（Info / Success / Warning / Error 四色，右侧可关闭）、滑块、链接按钮、白色小按钮、全宽强调色主按钮。
- **状态卡**按原版 `DescribeState` 的六种状态画：准备中 / 已连接（绿色圆底勾 + 光环）/ 未接入校园网 / 未连接 / 需要验证码 / 认证失败 / 正在认证 / 正在检测；在线时多显示一行「本机 IP / 已连接时长 / 下次检查」三列元数据，倒计时每秒刷新。
- **交互**：主按钮（立即连接 / 重新登录 / 正在认证… / 重新检测）、「…」更多菜单（刷新状态 / 切换出口运营商 / 重新读取配置 / 断开本机连接）、出口运营商下拉（快捷卡 + 设置页两处共用）、掉线自动重连开关（只改本次运行，写日志）、导航抽屉、主页 ↔ 设置 ↔ 高级设置 ↔ 关于切换。未接入的功能点击会弹顶部 InfoBar 说明「实验版暂未接入」。
- **踩到的坑**：GPUI 0.3 里 `anchored()` 浮层挂在「`.relative()` + `.id()`」的父元素上时，是按窗口坐标算原点的，菜单会飞到窗口中间；用一个无 id 的 `relative` 包装 div、把带 id 的按钮和 `deferred(anchored().anchor(TopLeft).offset(..))` 都作为它的子元素才定位正确。

## 结论

- **能做到**：窗口渲染、中文排版、异步不卡 UI（网络和 Wi-Fi 都在后台执行器）、Win32 原生接口（DPAPI / wlanapi）、门户 HTTP + GB18030 解码，这些在 Rust 里都是现成 crate 或几百行代码的事，没有卡点。
- **主要成本不在语言，在系统集成**：GPUI 是 pre-1.0，API 会破坏性变化；核心库不管输入框、托盘、验证码图片这些，得靠 `gpui-kit` / `gpui-component` 或者自己补；构建环境从零配起来比 .NET 麻烦（尤其是这台机器没有 MSVC）。
- **值得继续先做 spike**：如果真要替换 WinUI 3，下一步建议先验证三件事：接入 `gpui-component` 做账号密码输入框和验证码图片、托盘图标/最小化到托盘（可能需要自己调 `Shell_NotifyIconW` 或 `tray-icon` crate）、以及开机自启/单实例。这三样都有结论之后，再评估整体移植工作量。
