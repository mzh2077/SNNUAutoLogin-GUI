# Windows 端 Rust 重构实验（Rust + GPUI）

这个目录只存在于分支 `experiment/windows-rust`，用来验证「把 Windows 客户端用 Rust 重写」这件事靠不靠谱。技术选型照着最近热度很高的 Arke（文件管理器）和 Argus（任务管理器）来：**Rust + GPUI**（Zed 编辑器的 GPU 渲染界面框架，D3D11 后端）。

主干代码（`Windows/` 下的 WinUI 3 版）没有任何改动。

![运行截图](../../docs/screenshots/rust-experiment.png)

## 0.2.3：照原版 WinUI 把界面又对了一遍

0.2.2 把配色和画刷改成 WinUI 3 之后，这次逐段对照 `Windows/MainWindow/MainWindow.xaml`、`MainWindow.*.cs`、`ViewModels/*.cs` 和 `Shared/ConnectionRuleSync.cs` 重新复查，改掉的差异：

- **标题栏 / 关于页**：标题栏只剩 16px 图标 + 12px 半粗「SNNU 校园网助手」（去掉「Rust 实验版」小标签）；关于页去掉「实验版数据目录」卡片，开源许可右侧那行不再折行。
- **导航抽屉**：去掉自造的「导航」标题，顶部换成汉堡按钮，「关于」贴到抽屉底部（原版是 `FooterMenuItems`）。
- **提示文字**：去掉灰底带图标的 InfoBar 条。主页的提示按原版 `StatusNotice` 放进状态卡主按钮下方 8px（12px 灰字）；设置页 / 高级页没有提示位，同样只落一行 12px 小字，不再把整页往下推。
- **首次使用引导卡**：补上原版 `GuideCard`——没填学号时主页顶部显示「先填一下校园网账号」，学号、密码（小眼睛）、出口运营商三段加全宽「保存并连接」按钮，空学号 / 空密码分别红字提示「先填一下学号。」「再填一下密码。」。
- **验证码面板**：挪进状态卡（原版 `CaptchaPanel` 就在元信息和主按钮之间），结构是分隔线 →「需要验证码 / 按图输入后按回车」+「换一张」→ 104×38 图框 + 输入框 +「验证并登录」；去掉原版没有的「取消」链接。
- **设置页**：占位文案改成原版的「学号」「密码」，明文时的小眼睛图标换成 `ED1A`。
- **规则编辑改成 ContentDialog 的样子**：标题栏以下整块遮罩 + 居中 368 宽不透明白卡（`#F9F9F9` + 阴影），标题 20px；「匹配方式」从分段按钮改回下拉框（有线 / 无线（任意 SSID）/ 无线（指定 SSID））；SSID 行一直显示，非指定 SSID 时是禁用状态；密码框改回掩码 + 小眼睛，占位「校园网密码」/「留空表示不修改」；字段顺序改回 匹配方式、SSID、账号、密码、出口；校验失败不关对话框，红字贴在表单末尾。校验文案照 `ConnectionRuleSet.Validate` 逐条对齐（`最多只能配置 20 条连接规则`、`指定 SSID 的规则必须填写 SSID`、`账号不能为空`、`有线只能配置一条规则`、`无线（任意 SSID）只能配置一条规则`、`SSID「…」已经有一条规则了`、新建时 `请填写密码`）。
- **规则同步和原版通用**：`复制规则` / `粘贴同步` 改用原版 `Shared/ConnectionRuleSync.cs` 的 `SNNU-RULES-V1:` + Base64(JSON) 格式（camelCase 字段，枚举名 `Wired` / `WirelessAny` / `WirelessSsid`、`Campus` / `Mobile` / `Unicom` / `Telecom`，带独立密码），原版导出的令牌能直接粘进来，这边复制出去原版也认；粘贴按原版默认的「合并更新」合并（同网络规则覆盖，其余保留）。
- **展开卡默认状态**：开关开着的定时重新认证 / 设备监测 / 断网自动换 Wi-Fi 启动时默认展开（原版 `SetExpanderExpandable` 把 `IsExpanded` 和开关绑在一起）。
- **最近事件**：只记原版 `DescribeEvent` 认识的事件（登录成功、掉线重连、需要验证码、不在校园网等），10 分钟内同文案合并成一条并显示「重复 N 次」，最多 12 条；标题徽标显示「暂无」/「N 条」，空态「掉线、重连、失败会记录在这里」，复制文本是 `时间  文案（×N）`。
- **设备卡 / 规则卡**：摘要、空态、出错重试行、每行顶部分隔线（第一行也有）、「使用中」绿色标签、底部提示显隐，都按原版重排。
- 实测：规则令牌用原版格式导出 → 粘贴回来能合并；规则编辑对话框的必填校验、匹配方式下拉、引导卡空学号报错都在 910×1190 截图里核对过。

## 0.2.2：Windows 11 原生 Mica + WinUI 3 主题画刷

0.2.1 按「玻璃拟态」的路子把每张卡片都做成半透明渐变加阴影，看着像网页，不像 Windows。0.2.2 全部改回原版 WinUI 3 的做法：

- **窗口材质对应原版 `SystemBackdrop = new MicaBackdrop()`**：`platform::enable_window_mica()` 用 `DwmSetWindowAttribute` 设 `DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_MAINWINDOW (2)`（Mica，Win11 才支持），并设浅色材质（属性 20）和圆角（属性 33）。系统不支持时 `mica_enabled()` 返回 false，根背景退回 `SolidBackgroundFillColorBase`（`#F3F3F3`），跟原版 WinUI 的 `ApplyBackdropFallbackBackground` 行为一致。
- **界面画刷照抄 WinUI 3 浅色主题的 ThemeResource**：整窗透出 Mica，导航栏和内容区都不铺底色；卡片用 `CardBackgroundFillColorDefault`（`#B3FFFFFF`）+ `CardStrokeColorDefault`（`#0F000000`）1px 描边、圆角 8、无阴影；输入框 / 按钮 / 下拉框用 `ControlFillColorDefault`（`#B3FFFFFF`）+ `ControlStrokeColorDefault`，悬停 `ControlFillColorSecondary`（`#80FFFFFF`）、按下 `ControlFillColorTertiary`（`#4DFFFFFF`）；导航项 / 菜单项悬停用 `SubtleFillColorSecondary`（`#09000000`）；分隔线用 `DividerStrokeColorDefault`。
- **控件也改回 WinUI 的样子**：开关关着时是透明底 + 45% 黑描边的空心胶囊加深灰圆点，打开是强调色实心加白圆点；强调色主按钮去掉光晕，悬停 / 按下分别是 90% / 80% 的强调色（`#1975C5` / `#3183CA`），禁用时是 21.5% 黑底加半透明白字；标题栏按钮 46×32 悬停 6% 黑，关闭按钮悬停 `#C42B1C` 红底白字；下拉菜单是 `#F9F9F9` 实底加双层阴影；规则编辑里的分段按钮选中为强调色底白字；滑块轨道是 `#5C000000` 的中灰。
- 截图里窗口后面那层彩色条纹是测试时垫的色块窗口，用来看出 Mica 透出来的桌面色调；真实使用时透出来的是桌面壁纸，跟 Win11 设置、记事本一样。

（0.2.1 的亚克力玻璃层已经整段删掉，只留在 git 历史里。）

## 0.2.0 做到了什么

上一版只是把界面照着原版画了出来，真正能用的只有「读配置 + 巡检 + 自动登录」。0.2.0 把原版 Windows 客户端的功能在 Rust 里补齐了，现在是一个能日常挂着跑的实验客户端，界面、动效、托盘、自启、验证码、设备管理、连接规则都有了。

### 运行与数据

- **独立的数据目录**：`%LOCALAPPDATA%\SNNUAutoLogin\experiments\windows-rust\`，可以用环境变量 `SNNUAUTOLOGIN_RUST_HOME` 改。原版 `%LOCALAPPDATA%\SNNUAutoLogin\` 只读不写，两边互不影响。
- **第一次启动只读导入原版配置**：读原版的 `settings.json` 和 `secrets.json`（全局密码 + 各规则独立密码），账号、出口、巡检间隔、规则这些直接带过来。之后自己改了设置才在自己的目录写 `settings.json` / `secrets.json`。密码仍是 DPAPI（`CryptUnprotectData`，熵 `SNNU.AutoLogin.v1`），跟原版同一套格式。
- **22 个设置字段全部接上了**：账号、出口、开机自启、掉线重连、最小化到托盘、锁屏保持在线、在线检查间隔（4~120 秒滑块）、定时重认证（小时）、默认端口、同时在线设备守卫（开关、阈值 1~20、探测超时 1~30、代理兜底、校内 / 外网 / 最多 5 个备用探测目标）、断网自动换 Wi-Fi（开关、轮数 2~10、冷却 1~60 分钟、稳定等待 15~120 秒、保留备用）、连接规则。每次改动都会 normalize 后立刻存盘并通知引擎，不用重启。
- **`--tray` 启动隐藏**：开机自启项写的就是 `"exe" --tray`，起来后只待托盘里。

### 连接与巡检（后台引擎线程）

- **巡检**：按间隔探测认证门户（`userstatus.jsp`，GB18030），门户端口自动发现，端口变了会记一条日志。进程挂了或跳转门户页都按不可达处理，不会把「没网」误判成「可以登录」。
- **登录**：`/snnuportal/login` 表单，账号可带 `@mobile` 之类后缀自动识别出口，POST `account` / `password` / `yys`。已在线不重复提交。
- **自动重连**：离线的状态下自动尝试，失败计数到 3 次停手，两次自动尝试至少隔 60 秒，有验证码时暂停自动提交。
- **验证码**：状态变成「需要验证码」时下面会出现验证码面板，图片从门户接口拉取并显示，可以输入后提交、刷新图片。输入框空着的时候提交按钮是灰的。
- **定时重新认证**：按设定的小时数主动重登一次，防止校园网那边到点踢人。
- **同时在线设备守卫**：在线设备数超过阈值时探测外网（校内目标、外网目标、备用目标，直连失败可用系统代理兜底），连续 3 轮外网都不通就强制重新登录。
- **断网自动换 Wi-Fi**：连续若干轮外网不可达且门户也不可达时，用 `wlanapi` 扫描并切到备选 SSID，切换后等一段稳定时间再判断，失败会按顺序再试；冷却时间内不重复触发；开了「保留备用」就切到备选网络后停在那里。
- **锁屏 / 息屏 / 待机暂停**：隐藏顶层窗口 + `WTSRegisterSessionNotification` + `GUID_CONSOLE_DISPLAY_STATE`。锁屏、关屏、待机任一成立就暂停巡检和自动登录，界面标题栏和状态卡会提示「巡检暂停」；开了「锁屏时保持在线」就调 `SetThreadExecutionState` 顶着不睡。

### 在线设备

- 设备列表来自门户的 iframe 页，解析五列（上网 IP / MAC / 上线时间 / 设备名 / 位置）和每行的 `dm('session')`，带「本机」标记。主页的「在线设备」卡点开才加载，可以手动刷新。
- 非本机的设备可以点「强制下线」，走 `type=dm&sessionid=...` 那个接口（保留原查询参数）。

### 托盘、自启、单实例

- **托盘图标**：`Shell_NotifyIconW`，独立线程宿主窗口。图标用 `assets/app.ico`（运行时写到 `%TEMP%\snnuautologin-rs-tray.ico` 再 `LoadImageW`），提示文字随状态和账号变化（「已连接 · 42662134」之类）。
- **托盘菜单**：显示主窗口 / 立即连接（在线时是「重新登录」）/ 开机自动启动 / 掉线自动重连 / 关闭窗口时最小化到托盘 / 退出。前五项是勾选项，跟界面里的开关同步。
- **关闭窗口时最小化到托盘**：开着的话点 × 只是隐藏窗口，进程继续巡检；要退出走托盘菜单里的「退出」，或者先把开关关掉再点 ×。
- **开机自启**：写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名 `SNNUAutoLoginRust`（跟原版的 `SNNUAutoLogin` 分开），写完回读注册表校验；界面上显示的状态以注册表的真实值为准。
- **单实例**：命名互斥量 `Local\SNNUAutoLogin.Rust.Experimental.v1`。已经有一个在跑时，再启动的会广播注册消息唤醒旧实例的窗口，然后自己退出。
- **`--selftest`**：不开窗口跑一遍读配置、DPAPI 解密、读 SSID、可用 Wi-Fi、端口发现、在线状态、设备列表、连通性探测、自启状态、FFI 结构体尺寸，排查问题时先看这个。

### 设置项

| 项目 | 位置 | 说明 |
| --- | --- | --- |
| 学号、密码 | 设置页 / 主页快捷卡「修改」 | 自己实现的单行输入框，支持粘贴（Ctrl+V）、退格、回车确认、Esc 取消；密码默认掩码，右侧眼睛按钮切换明文；每次修改立即 DPAPI 写盘并通知引擎 |
| 出口运营商 | 主页快捷卡、设置页、规则编辑 | 校园网直连 / 中国移动 / 中国联通 / 中国电信，下拉菜单选择后保存 |
| 掉线自动重连、开机自动启动、锁屏保持在线、最小化到托盘 | 设置页 | 胶囊开关，保存即生效 |
| 在线检查间隔、定时重新认证 | 高级设置 · 连接 | 滑块可拖；重新认证间隔用 NumberBox（72 宽）+ 小时 / 天下拉，里面换算成小时存盘 |
| 设备守卫、换 Wi-Fi、探测目标 | 高级设置 | 开关开着才能展开；展开后 NumberBox 风格步进器（96 宽）、文本框、开关；三个探测目标可改 |
| 按网络切换账号 | 高级设置 · 连接规则 | 规则列表 + 新增 / 编辑 / 删除 / 上下移（原版 `↑ ↓ 编辑 删除`）。匹配方式分有线、任意无线、指定 SSID；有线 / 任意无线各只能一条，同一 SSID 不能重复，最多 20 条；每条规则可以单独填账号、出口和独立密码（DPAPI 存进 `secrets.json` 的 `Rules`），留空就用全局账号密码；编辑对话框是 ContentDialog 样式 |

### 更多菜单和快捷操作

- 状态卡右侧「…」：刷新状态、切换出口运营商、分隔线、断开本机连接（和原版 `MenuFlyout` 一致）。
- 主页「最近事件」：最多留 12 条在界面里显示，可滚动，「复制」「清空」在面板右上；空的时候显示「掉线、重连、失败会记录在这里」，标题徽标显示「暂无」或「N 条」。事件同时追加写入 `logs/app.log`，超过 1MB 自动截断重来。

## 动效

GPUI 自带 `with_animation`（定时动画）和 `with_spring`（弹簧物理动画），都没用第三方库：

- 状态图标：在线 / 离线 / 需要验证码等切换时弹簧放大回弹（`SpringConfig(420, 22, 1)`，0.55 → 1.0）。
- 在线光环：绿色圆底外面一圈淡绿光环做 2.8 秒呼吸循环。
- 忙碌状态：认证 / 检测时用 `PathBuilder` 自绘圆角弧段，每 0.9 秒转一圈。
- 开关：弹簧动画（`SpringConfig(460, 34, 1)`）驱动滑块位置（左 3 → 21）、圆点大小（12 → 14）和轨道 / 边框 / 圆点的颜色插值。
- 导航指示条：选中项的 3×16 强调色竖条用弹簧从 0 长到 16、淡入。
- 页面切换：整个页面内容 190ms 淡入 + 上移 6px。
- 提示小字：220ms 淡入；菜单、下拉：140ms 淡入 + 下移 4px。
- 导航抽屉：200ms 从左滑入；背后遮罩 160ms 渐显。
- 折叠区展开：在线设备列表、最近事件内容、定时重认证 / 设备守卫 / 换 Wi-Fi 的详情、探测设置区，都是淡入 + 小幅位移；规则对话框（遮罩 + 居中白卡）160ms 淡入。
- 验证码图片：拿到后 220ms 淡入。
- 日志：新出现的列表项（前 3 条）淡入 + 上移。
- 输入框：聚焦时边框变强调色，光标按 1 秒周期闪烁；按钮、链接、卡片有 hover / active 过渡。
- 系统开了「减少动画」时 GPUI 会把动画时长归零，界面直接跳到终态。

## 界面

界面整体按原版 WinUI 3 的 `Windows/MainWindow/MainWindow.xaml` 还原：

- **窗口框架**：`TitlebarOptions { appears_transparent: true }` 隐藏系统标题栏，自己画 32px 标题栏（16px 应用图标 + 12px 半粗「SNNU 校园网助手」，和原版一样；右侧 46px 宽的最小化 / 最大化 / 关闭按钮，用 `WindowControlArea` 保留系统拖拽、双击最大化与贴边行为）。默认 520×680、最小 420×560。
- **版式**：左侧 48px 紧凑导航（汉堡菜单 / 主页 / 设置 / 高级设置 / 底部关于；选中项 3×16px 强调色指示条 + `SubtleFillColorSecondary` 圆角底），点汉堡滑出 200px 宽抽屉（顶部关闭按钮，关于贴底）；内容区直接透出 Mica，页面内容单列 `max_w(640)` 居中，四个页面各自切显示，不重建页面。
- **色板与字号**：WinUI 3 浅色主题画刷（见上面 0.2.2 那一节），文字 `#1A1A1A / #5C5C5C / #8A8A8A` 三级、`#0067C0` 强调色、`#0F7B0F / #9D5D00 / #C42B1C` 状态色；28px 页面标题、14px 分组标题 / 行标题、12px 说明与标签、18px 状态标题。
- **图标**：正文用 `Microsoft YaHei UI`，图标用 `Segoe Fluent Icons`（跟原版 `FontIcon` 同一套码位）。应用图标和「关于」页的大图标直接用了 `Windows/Assets` 里的原图。
- **控件**：设置卡、胶囊开关、下拉框与浮层菜单（`anchored()` + 阴影 + 当前项高亮）、Expander 折叠卡（头行 + 通栏底线 + 内缩分隔线）、NumberBox 风格步进器、滑块、文本输入框、掩码密码框（小眼睛切换明文）、白色小按钮、全宽强调色主按钮、ContentDialog 样式规则对话框、主页首次使用引导卡。
- **状态卡**按原版 `DescribeState` 的几种状态画：准备中 / 已连接 / 未接入校园网 / 未连接 / 需要验证码 / 认证失败 / 正在认证 / 正在检测。在线时多一行「本机 IP / 已连接时长 / 下次检查」，离线时显示「当前网络 / 认证端口 / 下次检查」，倒计时每秒刷新。副标题会跟着自动重连开关变（「校园网正常」/「校园网正常，正在自动保持在线」）。

![设置页](../../docs/screenshots/rust-experiment-settings.png)

![高级设置](../../docs/screenshots/rust-experiment-advanced.png)

![关于](../../docs/screenshots/rust-experiment-about.png)

## 数据目录与自检

```
%LOCALAPPDATA%\SNNUAutoLogin\experiments\windows-rust\
  settings.json      # 自己在设置页改过之后才生成；之前只读原版的
  secrets.json       # 自己改过密码 / 规则独立密码后生成；DPAPI 密文
  logs\app.log       # 事件日志，>1MB 截断
```

`--selftest` 在本机的输出（2026-12-30，v0.2.3）：

```
SNNUAutoLogin Rust 实验版 v0.2.3
data dir: C:\Users\pc\AppData\Local\SNNUAutoLogin\experiments\windows-rust
settings: own account=42662134 operator=1(中国移动) interval=15s port=8603 auto_reconnect=true rules=0 auto_start=false minimize_to_tray=true keep_alive_on_lock=true guard=false failover=false
password: decrypted, 10 chars
wifi ssid: SNNU
wifi available: SNNU(92)
discovered port: Some(8603)
status on 8603: ONLINE OnlineInfo { account: Some("42662134@mobile"), ip: Some("10.138.21.131"), login_time: Some("2026-12-30 18:25:46") }
devices on 8603: 1 online 10.138.21.131(本机)
probe www.snnu.edu.cn: true
probe www.baidu.com: true
autostart enabled: false
ffi sanity: true
```

## 构建与运行

```bash
cd experiments/windows-rust
cargo build            # debug
cargo run              # 打开窗口
cargo run -- --tray    # 启动即隐藏到托盘
cargo build --release  # release
cargo test             # 15 个单元测试（配置、门户解析、设备列表、探测、FFI 结构体、自启）
./target/release/snnuautologin-rs.exe --selftest
```

Git Bash 里构建要先设好工具链路径和 `GPUI_SHADERS_DIR`，而且 `GPUI_SHADERS_DIR` 要给 Windows 绝对路径（给相对路径的话 build script 复制着色器会报 `os error 3`）：

```bash
export PATH="$HOME/.cargo/bin:$HOME/.rustup/toolchains/stable-x86_64-pc-windows-gnu/lib/rustlib/x86_64-pc-windows-gnu/bin/self-contained:$PATH"
export GPUI_SHADERS_DIR="$(pwd -W)/shaders"
cargo build -j 4
```

### 本机环境（没有 Visual Studio、不是管理员）

这台机器没装 Visual Studio / Windows SDK，也不是管理员，装不了 MSVC 工具链。所以走的是 **`x86_64-pc-windows-gnu`**（rustup 用户目录安装，免管理员）+ rsproxy 镜像。踩到的坑和绕法：

1. **没有 `as.exe`**：rustup 自带的 `dlltool.exe`（生成 raw-dylib 导入库用）会去调 `as.exe`，GNU 工具链里只有 `ld` 没有 `as`。把 MSYS2 `binutils` 里的 `as.exe`、`dlltool.exe` 需要的 DLL（`libintl-8.dll`、`libzstd.dll`、`libiconv-2.dll`、`libz-1.dll`）拷到
   `%USERPROFILE%\.rustup\toolchains\stable-x86_64-pc-windows-gnu\lib\rustlib\x86_64-pc-windows-gnu\bin\self-contained\`，
   编译时再把这个目录加进 `PATH`。
2. **GPUI 的 `windows-manifest` 特性需要 `rc.exe`**：GNU 工具链没有。做法是关掉 gpui 默认特性、直接依赖 `gpui_platform_windows`（`features = ["d3d11"]`），应用清单用 MSYS2 `windres` 单独编译成 `resources/manifest.o` 再由 `build.rs` 链进 exe。清单里开了 Common Controls v6 和 PerMonitorV2 DPI；没有它 `comctl32.dll` 会加载成 v5，缺 `TaskDialogIndirect`，启动直接 `STATUS_ENTRYPOINT_NOT_FOUND`（0xC0000139）。
3. **D3D11 着色器要 `fxc.exe`**：在 Windows 上 `gpui_renderer_d3d11` 的 `build.rs` 会调 `fxc.exe`（Windows SDK 自带）。这里用系统自带的 `d3dcompiler_47.dll` 的 `D3DCompile` 按同样入口点 / profile 预编译了 16 个 `.cso` 放在 `shaders/`，`.cargo/config.toml` 里用 `GPUI_SHADERS_DIR` 指给它。重新生成：
   `python tools/compile_gpui_shaders.py <cargo缓存里的 gpui_renderer_d3d11-0.3.0 目录>`（需要能 `ctypes.WinDLL("d3dcompiler_47.dll")` 的 Python，Windows 自带）。
4. **自带的 mingw 运行库没有 `libwtsapi32.a`**：链接 `WTSRegisterSessionNotification` 会报 `cannot find -lwtsapi32`。改成运行时 `LoadLibraryW("wtsapi32.dll")` + `GetProcAddress`，其余 Win32 调用仍然直接静态链接。
5. **crates.io 直连不稳**：`~/.cargo/config.toml` 换成了 `sparse+https://rsproxy.cn/index/`。

> 有 MSVC 工具链（VS Build Tools 或 VS 的 C++ 桌面工作负载）的机器不需要上面这些绕法，按常规 `cargo build` 即可，只是 `GPUI_SHADERS_DIR` 那步可以省掉、改回默认特性。

## 踩坑记录

- **GPUI 0.3.0 在非 100% 缩放下初次创建的窗口尺寸不对**：`WindowsDisplay` 用 `GetDpiForMonitor` 算缩放，而这个 API 对 PerMonitorV2 进程返回 96。结果 175% 的屏幕上窗口按 520×680 物理像素创建，接着窗口内部又用 `GetDpiForWindow`（1.75）排版，界面直接被裁掉一大半。0.2.0 在窗口创建 60ms 后按 `GetDpiForWindow` 重新 `SetWindowPos` 一次并居中（`platform::fit_and_center_main_window`），尺寸本来就对的时候什么也不做。
- **GPUI 0.3.0 弹簧动画的 `from`**：`SpringAnimation::new(cfg).from(x).to(y)` 编译不过，`.from` 定义在 `SpringAnimation<T>` 上，要先 `.to(y)` 再 `.from(x)`。
- **`with_animation` / `with_spring` 返回的不是 `Div`**：链尾带动画的函数返回类型要写 `impl IntoElement` 或 `AnyElement`；循环里有的条目带动画有的不带，就各自 `.into_any_element()`。
- **`anchored()` 浮层定位**：挂在「`.relative()` + `.id()`」的父元素上会按窗口坐标算原点，菜单飞到窗口中间；用一个无 id 的 `relative` 包装 div，把按钮和 `deferred(anchored().anchor(TopLeft).offset(..))` 都作为它的子元素才行。
- **单行输入框事件**：GPUI 没有现成文本框，自己维护 `FocusHandle` + 缓冲区 + `on_key_down`（退格、回车、Esc、Ctrl+V 读剪贴板、其余取 `key_char`）。`cx.read_from_clipboard()` 在 `Context<T>` 上（它 Deref 到 App），不用拿到 `&App`。
- **托盘 / 锁屏窗口的 WndProc 函数指针**：直接 `as usize` 在新编译器里报 `function_casts_as_integer`，要 `as *const () as usize`。
- **窗口位置的小插曲**：测试脚本用 `SetWindowPos(HWND_TOPMOST)` 抢前台时偶尔会把窗口挪位（点弹出的下拉菜单项那一下），这是测试脚本的副作用，正常鼠标操作没复现。
- **GPUI 0.3.0 的窗口透明**：`WindowBackgroundAppearance` 默认是 `Opaque`，`gpui_renderer_d3d11` 在 `render()` 里对 `Opaque` 清成 `[1,1,1,1]`、对其它值清成 `[0,0,0,0]`，所以不把 `window_background` 改成 `MicaBackdrop`，下面设什么系统材质都看不见。GPUI 自己只会调一次 `DwmSetWindowAttribute(38, 2)`，不会设深浅色（属性 20）和圆角（33），这两项在 `open_window` 回调里自己补（`platform::enable_window_mica`）；另外窗口非不透明时 GPUI 会自动关掉 ClearType 亚像素抗锯齿，文字走灰度抗锯齿。
- **mingw 自带的运行库里也没有 `libdwmapi.a`**：和 `wtsapi32` 一样，`DwmSetWindowAttribute` 改成 `LoadLibraryW("dwmapi.dll")` + `GetProcAddress` 运行时取。

## 实测数据（本机：Ultra 7 251HX / 15.7 GB / Win11，-j4）

| 项目 | 结果 |
| --- | --- |
| release 构建（依赖已编好，只重编本包） | 8 秒（0.2.2 重编实测；首次编依赖约 1 分 50 秒） |
| release exe 大小 | 40.2 MB（42,187,939 字节，含图标资源和清单） |
| debug exe 大小 | 约 440 MB（调试信息，别当真） |
| 运行时内存（启动并显示在线状态，5 秒后） | 工作集 80.3 MB，私有 83.8 MB |
| 冷启动到窗口可见 | 202 ~ 221 ms（6 次） |

已手工验证过的交互（真实鼠标点击 + 截图核对）：

- 四个页面切换、导航抽屉开关、更多菜单、出口运营商下拉（四项切换并落盘，已恢复原值）。
- 学号输入框键入 / 退格，落盘后内容正确；密码框键入 / 退格后 `--selftest` 显示解密长度 11 → 10，DPAPI 写回正常。
- 在线检查间隔滑块拖动（15 → 65 → 19 → 15 秒，每次落盘）；默认端口步进器 +1 / −1（8603 → 8604 → 8603）。
- 开机自启开关开 / 关：注册表 `SNNUAutoLoginRust` 写入 `"…\snnuautologin-rs.exe" --tray` 再删除，界面状态与注册表一致，信息条提示对应变化。
- 在线设备刷新（展开后显示 2 台、本机标记、IP / MAC / 上线时间 / 位置 / 端口），最近事件展开、复制到剪贴板（读剪贴板核对内容）、清空。
- 连接规则：新增（SSID 自动填当前 Wi-Fi、学号自动填全局账号）→ 保存 → 列表出现 → 删除，`settings.json` 里 `ConnectionRules` 对应变化。
- 「立即检测」：日志写入门户端口、校内目标、外网目标、两个备用目标全部可达。
- 点 × 关窗：窗口隐藏、进程存活；再启动一个实例：唤醒旧窗口，新实例自己退出（退出码 0）。
- 0.2.2 改回原生 Mica 和 WinUI 画刷后又点了一遍：四个页面、导航抽屉、更多菜单、出口运营商下拉、开关切换、关闭按钮悬停变红底白叉、在线设备卡片、最小窗口 420×560，交互都正常。
- 0.2.3 复核：规则编辑对话框（下拉、掩码密码、必填报「请填写密码」、取消）、原版格式令牌的复制 / 粘贴、空账号配置下的引导卡（「先填一下学号。」）、开关开着时展开卡默认展开，都用真实点击和截图核对过；测试后实验版设置已恢复（定时重新认证 / 设备守卫 / 换 Wi-Fi 关闭，规则清空，掉线自动重连与锁屏保持在线打开）。

没有在实机上点的按钮（这些会动用户的真实网络，只做了代码走查和编译检查）：重新登录、验证码提交（本机当前在线、自动重登时没遇到验证码，验证码的登录页解析有单元测试覆盖）、强制下线、断开本机连接、断网自动换 Wi-Fi 的真实切换、设备守卫触发强制重登。开机自启测试写入的注册表项已经删掉，实验数据目录也清掉重开过一次（现在里面只有导入后的日志）。

## 结论

- **可行**：Rust + GPUI 0.3.0 已经能把原版 WinUI 客户端的界面和功能都做出来。网络请求（ureq）、GB18030 解码（encoding_rs）、DPAPI / wlanapi / 托盘 / 锁屏监听（手写 extern 声明 + 少量 FFI）都有现成办法，没有卡点。
- **原生窗口材质能做**：Mica 用 `DwmSetWindowAttribute(38, 2)` 就跟原版 `MicaBackdrop` 一样透出桌面色调；界面层照 WinUI 3 的 ThemeResource 画（半透明白 + 1px 黑描边），观感跟原版基本一致。没做的是深色主题和跟随系统强调色（原版 WinUI 会自动跟，这里写死浅色 + `#0067C0`）。
- **代价是自绘控件多**：GPUI 核心库只有布局和绘制，输入框、滑块、开关、下拉、托盘、验证码图片都要自己写。界面代码约 5900 行，引擎约 1100 行，平台层约 1000 行，其余是配置和协议解析。
- **GPUI 还是 pre-1.0**：0.3.0 的 API 和文档都不算稳定，这次就踩了 DPI 和弹簧动画方法顺序两个坑，以后升级大概率还得改代码。
- **下一步**：如果要真的替换 WinUI 3，还缺自动更新、系统通知气泡、安装包打包、多语言这些边角；界面里比较值得补的是给输入框加真正的 IME / 选区支持（现在是逐键处理，中文 SSID 输入要能走输入法还需要接 `EntityInputHandler`）。
