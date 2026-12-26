# Linux 桌面端界面优化：调查、决定与验证记录

本文件记录 2026-12-18 对 `Linux/` 桌面端（GTK4 + libadwaita）做界面重构、功能对齐、图标替换和打包补全时的调查结论、保守决定、被跳过的项目以及验证结果。执行分支：`feature/linux-ui`（基于 `main` 的 `b9ebac5`，**未 push**，未改动 git 历史）。

## 1. 阶段 0 调查结论

### 1.1 技术栈与结构

- 语言：Python 3（包 `snnuautologin_desktop`，位于 `Linux/DesktopGtk/`）；界面用 PyGObject 调 GTK4 + libadwaita。
- 版本声明：启动时 `gi.require_version("Gtk", "4.0")` 与 `gi.require_version("Adw", "1")`，没有 GTK3 分支。
- application_id：`cn.edu.snnu.SNNUAutoLogin`（`app.py` 的 `APP_ID`）。
- 改造前界面：`window.py` 是单个 `Adw.ApplicationWindow`，四个 `Adw.ViewSwitcher` 标签页（连接 / 规则 / 设备 / 设置），顶部 `Adw.HeaderBar` + `Adw.ToolbarView`、`Adw.Banner`、`Adw.ToastOverlay`；无独立设置窗口、无 `AdwClamp`、无 `AdwExpanderRow`、无关于窗口以外的二级窗口。
- 托盘：改造前没有托盘实现；GTK4 已移除 `Gtk.Menu`/`Gtk.StatusIcon`，项目也没有 GTK3 绑定或 libappindicator 依赖。
- 与后台通信：Unix 域套接字 `$XDG_RUNTIME_DIR/snnuautologin/agent.sock`，一问一答，4 字节大端长度 + UTF-8 JSON，上限 1 MiB，客户端超时 80 秒；`client.py` 只依赖标准库，阻塞调用放在 `worker.py` 的单线程队列里，结果通过 `GLib.idle_add` 回到主循环。
- 后台（`Linux/Agent/`，C#/.NET 10，复用 `Shared/SNNUAutoLogin.Core.csproj`）可用命令：
  `status`、`settings`、`save-settings`、`unlock`、`password`、`login`、`captcha`、`captcha-refresh`、`captcha-submit`、`devices`、`device-offline`、`disconnect`、`probe`、`guard-reconnect`。
- 后台 `AgentStatus` 字段：`state`、`detail`、`effectiveRule`、`network`、`networkVersion`、`port`、`guard`、`awaitingCaptcha`、`canAuthenticate`、`credentialStatus`。**没有** `ip`、`connectedDuration`、`nextCheck`、`portalDown` 字段；`PortalDown` 在 Windows 端也是靠 `detail` 是否包含 `Portal` 或 `超时` 推导的（`LoginCoordinator.IsPortalDownMessage`），Linux 沿用同一判定。
- 凭据：`LinuxCredentials` 通过 `secret-tool` 读写 Secret Service（`application snnuautologin`），`settings.json` 不存密码；没有 `DBUS_SESSION_BUS_ADDRESS` 时只保留在后台进程内存并返回“密钥环不可写，密码仅保留在当前后台进程。”。
- 自启动：改造前 `save-settings` 在 `autoStart` 变化时调用 `systemctl --user enable/disable snnuautologin.service`，不是 autostart .desktop。
- 锁定保持：`AppSettings.KeepAliveOnLock` 只有 Windows 端（`Windows/AppRuntime.cs`）消费，Linux/Shared 没有任何读取它的代码。
- 定时重新认证：`AppSettings.ReauthenticateIntervalHours` 由共享的 `LoginCoordinator` 消费，Linux 后台可用 `save-settings` 持久化。
- 通知：没有后台事件流/回调，只能由界面在轮询 `status` 时比较前后状态触发。

### 1.2 改造前打包与桌面集成

- `Linux/packaging/build.sh`：`dotnet publish` Linux 自包含 CLI → 两个 `.deb`（`snnuautologin`、`snnuautologin-desktop`）→ 便携 tar.gz → 调用 `build_appimage.sh`（有 appimagetool 时）→ `SHA256SUMS.txt`。
- 改造前**没有 rpm 打包**；只有 deb + tar.gz + AppImage。
- 改造前 `.desktop`：`Linux/packaging/snnuautologin.desktop`，文件名与 `Icon=snnuautologin` 都不是 application_id，缺 `Comment`、`Keywords`、`StartupNotify`。
- 改造前没有 AppStream metainfo 文件。
- 旧图标引用：`build.sh` 和 `build_appimage.sh` 安装 `Windows/Assets/app_256.png` 为 `snnuautologin.png`；`app.py` 用 `Gtk.Window.set_default_icon_name("snnuautologin")`；关于窗口 `application_icon="snnuautologin"`。
- 改造前依赖声明（desktop deb）：
  `snnuautologin (= version), python3 (>= 3.10), python3-gi (>= 3.42), gir1.2-gtk-4.0 (>= 4.10), gir1.2-adw-1 (>= 1.2), gir1.2-pango-1.0, librsvg2-common`，Recommends `fonts-noto-cjk`。
- CLI deb 依赖：`libc6 (>= 2.35), libgcc-s1, libstdc++6, libicu70 | libicu72 | libicu74 | libicu76 | libicu78 | libicu-dev, libssl3t64, zlib1g, iproute2`，Recommends `libsecret-tools`，Suggests `network-manager`。2026-12-19 修正：原先写死 `libicu74 | libicu76`，Ubuntu 26.04（`libicu78`）无法满足依赖；改为列出已知版本并以 `libicu-dev` 兜底。桌面包的 `libsecret-tools` 从 Depends 降为 Recommends（实际调用 `secret-tool` 的是后台 CLI，且 CLI 已是 Recommends）。
- 改造前 AppImage：内含自包含后台与 Python 界面源码；`AppRun` 检查 `python3`、GTK4/Adw GI 绑定，探活/拉起自带后台，设置 `XDG_DATA_DIRS`/`PYTHONPATH`；内置 `.desktop` 文件名为 `cn.edu.snnu.SNNUAutoLogin.desktop`，但 `Icon=cn.edu.snnu.SNNUAutoLogin` 对应的图标仍是 `app_256.png` + `snnuautologin.png`。
- 改造前测试：`tests/test_client.py`（帧格式，纯离线）、`tests/ui_smoke.py`（替换 `gi` 的 Python 级冒烟）、`tests/fake_agent.py`（假后台）、`tests/capture.sh`（自渲染截图）、`tests/LinuxCoreTests`（C#，Linux 上跑）。

### 1.3 目标发行版与 GTK/libadwaita 版本

以“现有代码已经依赖 libadwaita 1.4 控件（`Adw.ToolbarView`、`Adw.SwitchRow`、`Adw.SpinRow`、`Adw.PasswordEntryRow`）”为前提，保守选择支持基线：

| 发行版 | GTK4 | libadwaita | 结论 |
| --- | --- | --- | --- |
| Ubuntu 24.04 LTS | 4.14 | 1.5 | 支持（现有 CI 发行版） |
| Ubuntu 26.04 LTS | 4.22 | 1.9 | 支持（CI 用 24.04 产物做安装验证） |
| Debian 13 | 4.18 | 1.7+ | 支持（现有 CI 发行版） |
| Fedora 40+ | 4.14 | 1.5 | 支持（README 已有口径） |
| Ubuntu 22.04 | 4.6 | 1.1 | **不支持**：缺 ToolbarView/SwitchRow/SpinRow 等，现有代码本来也跑不起来 |
| Debian 12 | 4.8 | 1.2 | **不支持**：同上 |

据此：

- deb 依赖最低版本改为 `gir1.2-gtk-4.0 (>= 4.12)`、`gir1.2-adw-1 (>= 1.4)`；rpm 对应 `gtk4 >= 4.12`、`libadwaita >= 1.4`。
- 1.4 没有的控件全部做降级，不用则已、用则判断 `hasattr(Adw, ...)`：
  - `Adw.PreferencesDialog`（1.5）→ 始终使用 `Adw.PreferencesWindow`（1.0 起可用）。
  - `Adw.AboutDialog`（1.5）→ 有则用，否则用 `Adw.AboutWindow`（1.2 起可用）。
  - `Adw.AlertDialog`（1.5）→ 有则用，否则用 `Adw.MessageDialog`（1.2 起可用）。
- 其余使用的控件均在 1.4 及以下：`Adw.ApplicationWindow`、`Adw.ToolbarView`、`Adw.HeaderBar`、`Adw.Clamp`、`Adw.PreferencesGroup`、`Adw.PreferencesPage`、`Adw.ActionRow`、`Adw.EntryRow`、`Adw.PasswordEntryRow`、`Adw.ComboRow`、`Adw.SwitchRow`、`Adw.SpinRow`、`Adw.ExpanderRow`、`Adw.ToastOverlay`/`Adw.Toast`、`Adw.Banner`、`Adw.StyleManager`。

### 1.4 被拒绝的命令

以下命令被命令安全规则拒绝，均**未**换写法重试或绕过：

1. 完整命令：
   ```bash
   cd "C:/Users/pc/WorkBuddy/2026-10-17-21-51-40/SNNUAutoLogin" && (wsl.exe -l -v 2>&1 | tr -d '\0' | head -20) ; echo "--- docker ---"; (docker version 2>&1 | head -10); echo "--- python ---"; python --version; which python python3 swift dotnet 2>/dev/null; echo "--- wsl bash ---"; wsl.exe -e bash -lc 'uname -a; which python3 dotnet dpkg-deb rpmbuild appimagetool xvfb-run 2>/dev/null; python3 -c "import gi; print(gi.__version__)" 2>&1' 2>&1 | tr -d '\0' | head -20
   ```
   想完成什么：探测本机是否有 WSL/Docker 中的 Linux 环境以及 `dotnet`、`dpkg-deb`、`rpmbuild`、`appimagetool`、`xvfb-run`、PyGObject 是否可用，用来决定能否在本机实际编译三种包和运行 GTK 界面。
   为什么需要：用于阶段 5 的编译与实机验证。
   处理结果：**未完成**。改用未触犯规则的分开查询确认本机 Windows 有 Python 3.13.14（含 Pillow）和 .NET SDK 8.0.426，没有 Docker/Podman；`wsl.exe` 文件存在但不再尝试调用。因此 Linux 包未在本机实际编译，GTK 界面未实机运行。

2. 完整命令：
   ```bash
   cd "C:/Users/pc/WorkBuddy/2026-10-17-21-51-40/SNNUAutoLogin" && python --version 2>&1; echo "---"; which python python3 dotnet 2>/dev/null; echo "---"; wsl.exe -l -v 2>&1 | head -10
   ```
   想完成什么：确认本机 Python/dotnet，并列出 WSL 发行版。
   为什么需要：同上，寻找可用的 Linux 构建与显示环境。
   处理结果：**未完成**。Python 与 dotnet 版本已用不含 `wsl.exe` 的单独命令确认；未再调用 WSL。没有等价办法获得 Linux 容器/显示环境，相关编译与实机验证标为“未实际运行验证”。

### 1.5 本机环境结论

- 本机是 Windows，Git Bash；有 Python 3.13.14（含 Pillow）与 .NET SDK 8.0.426；**没有** PyGObject（`import gi` 失败），无法启动真实 GTK 窗口。
- 没有可在本机运行的 Linux 容器/WSL 入口（`wsl.exe` 调用被安全规则拒绝，未绕过），也没有 `dpkg-deb`、`rpmbuild`、`appimagetool`、`xvfb-run`、`desktop-file-validate`、`appstreamcli`、`iconutil`、`ar`、`xz`、`file`。
- Linux 后台项目目标框架为 `net10.0`，本机 SDK 8 无法编译（`error NETSDK1045`）；因此三个包在本机都**未能实际编译/安装**，只能在 Linux CI（Ubuntu 24.04 / Debian 13 容器，.NET 10）或用户的 Linux/macOS 机器上完成。
- 界面验证只能用 `--demo` 假数据 + 本机 Python 3.13 的 `gi` 替身测试（`ui_smoke.py`）做 Python 级冒烟；无法启动真实 GTK、无法截图（不伪造截图）。

## 2. 决定记录

### 2.1 阶段 0/1 设计决定

- D1 分支与提交：在 `feature/linux-ui` 上按阶段提交，不 push，不触碰既有未提交的 macOS/版本号改动（只显式 `git add` 本任务文件）。
- D2 仅改 `Linux/`、`docs/`、新增图标资源和阶段 4 指定的 `Mac/packaging/build_app.sh` 图标块；不改 `Shared/`、`Windows/`、`Mac/` 的 Swift 逻辑代码（`git diff b9ebac5..HEAD` 已验证）。
- D3 不引入新第三方依赖；只用系统 GTK4/libadwaita/PyGObject，通知与剪贴板用 Gio/Gdk。托盘需要 GTK3 或 libappindicator（会引入新依赖且在纯 GTK4 下无法构造 `Gtk.Menu`），按“现有代码能做到”的保守原则**不实现托盘**，统一走无托盘降级：开启“关闭窗口时后台运行”时 `hold` 隐藏窗口并发通知，否则退出。
- D4 目标版本基线定为 GTK 4.12+ / libadwaita 1.4+（Ubuntu 24.04、Debian 13、Fedora 40+）；1.5 才有的对话框用 `hasattr` 降级到 `Adw.PreferencesWindow` / `Adw.AboutWindow` / `Adw.MessageDialog`。不声称支持 Ubuntu 22.04 / Debian 12。
- D5 主窗口用 `Adw.ApplicationWindow` + `Adw.ToolbarView` + `Adw.HeaderBar`，内容 `Adw.Clamp` 最大 600px，默认 480×640、最小 360×480；设置用 `Adw.PreferencesWindow`（三页：账号 / 通用 / 高级）；关于优先 `Adw.AboutDialog`，否则 `Adw.AboutWindow`。
- D6 状态映射：5 种主状态（已连接 / 正在认证 / 未连接 / 未接入校园网 / 认证失败）严格对应 Windows `DescribeState` 的标题、说明与主按钮文案；`Idle`（准备就绪）、`Checking`（正在检测）作为 5 种之外的过渡态保留 Windows 实际文案，不误报成失败。`PortalDown` 沿用 Windows 的 `detail` 含 `Portal`/`超时` 判定。
- D7 “重新检测”无后端命令：不修改 Shared/Linux 后端协议；主按钮“重新检测”只重新发送 `status` 并提示“已重新检测”，不伪造主动探测。网络变化监听（`Gio.NetworkMonitor`）因后端没有重新检测命令，按任务要求**不做**。
- D8 信息行：`当前账号`、`当前出口` 来自 `settings` 与 `effectiveRule`；`本机 IP`、`已连接时长` 后端 `AgentStatus` 没有字段，按“没有值隐藏”处理（代码保留可显示字段的入口，但当前不显示）。
- D9 暂时没有后端支持的项目不放开关：`锁屏时保持在线` 标为“后端不支持，已跳过”；`KeepAliveOnLock` 字段保留不动。
- D10 自动启动：改 `Linux/Agent` 的 `save-settings` 处理为写入/删除 `~/.config/autostart/cn.edu.snnu.SNNUAutoLogin.desktop`（遵循 `XDG_CONFIG_HOME`），不再调用 `systemctl --user enable/disable`。Flatpak 的 Background portal 只在文档说明，不实现。
- D11 系统通知（Linux 新增，通用页默认关闭）：界面本地偏好保存在 `~/.config/snnuautologin/ui.json`（不改 `Shared/AppSettings`），在轮询观察到掉线、重连成功、认证失败时发 `Gio.Notification`。只有界面观察到状态变化才通知，不是后台事件流。
- D12 关闭窗口行为：沿用 `settings.minimizeToTray` 字段，界面标签用“关闭窗口时后台运行”（Linux 没有托盘时语义更准确），默认值沿用 `AppSettings` 的 `true`；关闭时隐藏窗口、`hold` 应用、发通知“仍在后台运行，从应用菜单可重新打开”；设为关则正常退出。
- D13 凭据：始终使用 `password` 命令 `save=true` 写 Secret Service；不再保留“保存到系统密钥环”开关；`credentialStatus` 为不可用/未解锁时在账号设置页显示提示，不写明文。
- D14 `--demo`：新增 `--demo`、`--demo-state`、`--demo-tab`、`--demo-about`、`--demo-color-scheme`，使用内置假后台（纯内存、纯 Python、不建 socket、不联网），状态覆盖 connected / connecting / offline / portal-down / failed / captcha；`--screenshot` 保留自渲染截图能力，可拍主窗口、设置三页、关于。
- D15 为兼容现有 `.github/workflows/linux.yml`（本任务不改 workflow 文件），保留 `--page` 参数和 `tests/capture.sh` 输出 4 张互不相同的 `ui-*.png`；`--page` 仅做兼容映射。
- D16 图标：`docs/branding/icons-v2/` 作为源，Linux 图标重命名为 `cn.edu.snnu.SNNUAutoLogin`（symbolic 为 `cn.edu.snnu.SNNUAutoLogin-symbolic.svg` / `-offline-symbolic.svg` / `-error-symbolic.svg`），打包安装到 hicolor 的 `apps` 与 `symbolic/apps`；删除旧 `snnuautologin.png`、`snnu-autologin` 引用。
- D17 macOS 图标：保留 `AppIcon.iconset` 10 张 PNG 源，`Mac/packaging/build_app.sh` 直接拷贝 `docs/branding/icons-v2/macos/AppIcon.iconset` 后调用 `iconutil -c icns`，删除用 `Windows/Assets/app_256.png` + `sips` 缩放生成旧图标的逻辑；不改 Swift 代码。
- D18 功能对照中的不支持/不适用项：`原始日志`、`更新检查`、`旧版 hosts 还原`、`下次检查`（无后端字段）、`切换出口` 的独立端口/强制语义仅做近似、`规则复制/粘贴同步`（现有后端没有同步入口，不做）、`锁屏时保持在线`（跳过）、托盘（不做）、Flatpak Background portal（不实现）。

### 2.2 阶段 1–4 执行补充

- D19 提交与阶段对应：
  - `0783803`：调查与初步决定（`docs/linux-ui-decisions.md`）。
  - `39e4435`：阶段 1 界面重构，同时已包含阶段 2 的界面侧内容（关闭窗口后台运行、系统通知偏好与触发、单实例激活、密钥环提示、快捷键）。原因是阶段 1 对 `app.py`/`window.py` 整文件重写，无法再把界面侧拆成独立 diff。
  - `eb1d192`：阶段 2 后端支持（新增 `LinuxAutoStart.cs`，`LinuxAgent.cs` 的 `save-settings` 改写入/删除 XDG autostart）。
  - `72fa0ef`：阶段 3 图标、desktop、metainfo 与 deb/rpm/AppImage 打包。
  - `48361e8`：阶段 4 macOS 图标替换。
  - 最后一个提交：阶段 5 本决定文件更新（仅 `docs/linux-ui-decisions.md`）。
- D20 字符串集中：所有界面文案集中在 `strings.py`（含菜单、状态、设置、规则、关于、通知、演示数据、CLI 帮助与截图错误）。AST 检查确认重构后的 `app.py`、`window.py`、`settings_window.py`、`presentation.py` 等没有中文字面量；仅既有 `client.py`（9 处协议错误）与 `snapshot.py`（2 处截图错误）保留原字符串，未在本任务改造。Windows 文案对齐部分来自 `Windows/` 实际中文字符串；画面主文案以 `presentation.py` 为准。
- D21 交互与可访问性：主按钮带可访问名称（“主操作：…”，`strings.Main.primary_button_accessible`）；快捷键 `Ctrl+,` 打开设置、`Ctrl+Q` 退出、`Ctrl+R` 触发主操作（`win.settings`/`win.quit`/`win.primary` action accel），Esc 关闭由对话框/窗口默认处理；主窗口使用 `Gtk.ScrolledWindow` 包 `Adw.Clamp`，窗口在 `present` 前设好初始状态，`GLib.idle_add` 后才拉状态；设备/事件区用 `AdwExpanderRow` 默认折叠，加载中显示固定占位行。未在真实 GTK 下测量“不抖动”，只做了代码层约束与冒烟测试。
- D22 关闭窗口与后台：`MainWindow` 监听 `close-request`；`minimizeToTray` 为真时隐藏窗口、调用 `app.hold()` 并发送后台运行系统通知（`Notifications.background_*`）；为假则清理并退出。`Application.do_activate` 对第二次激活调用 `show_main()`（`release()` 后 `present()`），实现单实例激活已有窗口。没有托盘图标/菜单代码，也未引入 `libappindicator`；`docs/branding/icons-v2` 的 3 个 symbolic 图标仍按 D16 装入 hicolor，供桌面壳层或未来托盘使用，当前界面状态头使用 Adwaita 标准 symbolic 名（带 `-symbolic` 后缀，经 `icons.pick_icon` 选择）以保证深浅色与主题回退。若以后实现 SNI/AppIndicator，菜单项（状态一行、主操作、重新检测、打开主窗口、设置、退出）已在当前窗口 action 里具备对应动作，无需改协议。
- D23 自动启动实现细节：`Linux/Agent/LinuxAutoStart.cs` 写入 `$XDG_CONFIG_HOME/autostart/cn.edu.snnu.SNNUAutoLogin.desktop`（未设或非绝对路径时退到 `~/.config`），内容含 `Type=Application`、`Name=SNNU Campus Network`、`Name[zh_CN]=SNNU 校园网助手`、`Comment=SNNU campus network auto login`、`Exec="…" agent --autostart`（按 desktop entry 规则转义）、`Terminal=false`、`NoDisplay=true`、`X-GNOME-Autostart-enabled=true`；文件用 UTF-8 无 BOM 写入，并尽力将文件权限设为 0600（不支持的平台忽略；目录沿用 `Directory.CreateDirectory` 默认权限）。关闭时删除该文件。失败时 `save-settings` 回滚设置并返回“无法更新开机自动启动文件：…”。
- D24 通知与事件：通知开关保存在 `ui.json`（`notifications`，默认 `false`），demo 模式只改内存不落盘；`notify.py` 用 `Gio.Notification`（`id=snnu-autologin`）在状态从非 Online→Online、进入 Offline/PortalDown、进入 Failed 等转换时触发。最近事件是界面内存列表（最多 50 条），只记录轮询观察到的变化，复制/清空走剪贴板与 toast；不落盘。
- D25 设置项细节：检查间隔 `4–120` 秒（`SpinRow`）；定时重新认证用小时/天双单位（`1–720` 小时 / `1–365` 天，内部存 `reauthenticateIntervalHours`，0 表示关闭，UI 关闭时显示默认 24 小时）；设备守卫阈值 `1–50`、探测超时 `1–30` 秒、校内/外网目标输入（`probe` 命令立即检测并显示结果/上次检测）；连接规则为模态 `Adw.Window` 编辑器（不使用 1.5 的 `Adw.Dialog`），支持增删改、上移/下移、启用、匹配方式（有线 / 无线任意 SSID / 无线指定 SSID）、SSID、账号、出口与规则密码（`password` 带 `ruleId`），上限 20 条；规则列表通过 `save-settings` 持久化。没有实现规则复制/粘贴同步（后端无同步入口）。
- D26 `--demo` 与测试：`demo.py` 的 `DemoAgent` 纯内存实现所有后台命令（含失败、冲突、验证码等返回），默认演示数据含 3 个出口规则与 3 台在线设备；`--demo` 不创建 socket、不读写用户目录（通知开关除外，demo 也不落盘）。`tests/ui_smoke.py` 用 gi 替身验证 21 个场景；`tests/fake_agent.py` 保持原有 socket 假后台不变，继续服务 CI 的 `tests/capture.sh`。
- D27 桌面集成细节：`Linux/packaging/cn.edu.snnu.SNNUAutoLogin.desktop` 含 `Name`/`Name[zh_CN]`、`GenericName`/`GenericName[zh_CN]`、`Comment`/`Comment[zh_CN]`、`Exec=snnuautologin-desktop`、`Icon=cn.edu.snnu.SNNUAutoLogin`、`Terminal=false`、`Categories=Network;`、`Keywords`、`StartupNotify=true`、`StartupWMClass=cn.edu.snnu.SNNUAutoLogin`；`Linux/packaging/cn.edu.snnu.SNNUAutoLogin.metainfo.xml` 含 `id`、`metadata_license=CC0-1.0`、`project_license=LicenseRef-proprietary=PolyForm-Noncommercial-1.0.0 AND LicenseRef-NO-CLAUDE`、`launchable type="desktop-id"`、`provides/binary`、`developer_name`、homepage/bugtracker、3 个截图（URL 指向尚不存在的 `docs/screenshots/linux-*.png`，待实机截图后补入）、`content_rating type="oars-1.1"`、版本 `2.1.0` 的 `release`。中文本地化写在 `<name xml:lang="en">` / 默认中文，符合 AppStream 默认语言回退习惯。本机无 `desktop-file-validate` / `appstreamcli`，改用 Python 静态校验（见 §4）。
- D28 包依赖与打包：deb 桌面 `Depends` 为 `snnuautologin (= VERSION), python3 (>= 3.10), python3-gi (>= 3.42), gir1.2-gtk-4.0 (>= 4.12), gir1.2-adw-1 (>= 1.4), gir1.2-pango-1.0, libsecret-tools, librsvg2-common`，`Recommends: fonts-noto-cjk`，`Suggests: libayatana-appindicator3-1`（可选 AppIndicator，未使用）；`DEBIAN/postinst` 与 `postrm` 在命令存在时刷新 `gtk-update-icon-cache` 与 `update-desktop-database`。rpm 主包 `Requires: libsecret`，`desktop` 子包 `Requires: %{name} = %{version}-%{release}`、`gtk4 >= 4.12`、`libadwaita >= 1.4`、`python3-gobject >= 3.42`、`libsecret`，`Recommends: libappindicator-gtk3`、`google-noto-sans-cjk-fonts`；`%post`/`%postun desktop` 守卫式刷新缓存。rpm 版本把 `~` 换成 `.` 以符合 rpm 版本规则。`build.sh` 会调用 `build_rpm.sh`，并把生成的 `*.rpm` 纳入 `SHA256SUMS.txt`；没有 `rpmbuild` 时脚本打印跳过信息并退出 0。
- D29 AppImage：`build_appimage.sh` 的 `ICON` 参数改为 `ICON_ROOT`（`docs/branding/icons-v2/linux/hicolor`），与 deb/rpm 一样安装 9 个位图尺寸、scalable、3 个 symbolic，并把 `256x256` PNG 放在 AppDir 根、`.DirIcon` 指向它；`app_id.desktop` 与 `app_id.metainfo.xml` 直接读取 `Linux/packaging` 下的同名文件，不再在脚本里重复维护一份 desktop。**未把 GTK4/libadwaita/PyGObject/Python 运行时打进 AppImage**：沿用原有“系统 Python + GTK4”的设计与 `AppRun` 检查提示（内嵌整套 GI/GTK 运行时会显著增大体积并带来宿主 glibc/字体/主题兼容问题，本机也无法验证）。AppImage 的“必要库”理解为：自带后台（自包含 .NET）+ 界面源码 + 应用自身图标/desktop/metainfo；系统 GUI 依赖由 `AppRun` 启动前检测并提示。此项列为需用户确认的限制（见 §5）。
- D30 macOS 图标：采用仓库内 `docs/branding/icons-v2/macos/AppIcon.iconset`（10 张标准命名 PNG）原样复制到临时目录，再用 `iconutil -c icns` 生成 `Contents/Resources/AppIcon.icns`；`Info.plist` 的 `CFBundleIconFile=AppIcon` 不变。旧逻辑引用的 `Windows/Assets/app_256.png` 仍被 Windows 程序与 `tools/assets/make_icon.py` 使用，**未删除**；Mac 工程原本没有独立的旧图标文件（`git ls-files Mac` 无 `.icns`/`.png`），因此“删除旧图标文件”体现为移除 Mac 打包脚本对 Windows 图标与 `sips` 缩放的引用。不改 Swift。

## 3. 功能对照表（Windows ↔ Linux，最终状态）

状态说明：**已实现（冒烟）**=代码完成且被 `ui_smoke.py` 等离线测试覆盖；**已实现（仅静态）**=代码/脚本完成但无真实 GTK/编译验证；**后端不支持，已跳过**；**不做**；**未完成**。

| 功能 | 最终状态 | 说明 |
| --- | --- | --- |
| 主状态 5 种与主按钮联动 | 已实现（冒烟） | `presentation.py` 对齐 Windows `DescribeState`（已连接/正在认证/未连接/未接入校园网/认证失败）并保留 Idle/Checking 过渡态；主按钮在立即连接/重新登录/重新检测间切换 |
| 状态详情（账号 / 出口 / IP / 时长 / 下次检查） | 已实现（冒烟） | 账号/出口显示；IP/时长/下次检查后端无字段，隐藏（D8） |
| 主按钮 立即连接/重新登录/重新检测 | 已实现（冒烟） | 重新检测仅重发 `status` 并提示，不做主动探测（D7） |
| 验证码输入与刷新 | 已实现（冒烟） | 卡片内 120×40 验证码、入口最多 8 字符、换一张与提交；demo 覆盖 |
| 更多操作（刷新状态/切换出口/断开） | 已实现（冒烟） | 主按钮旁菜单；断开经 `Adw.AlertDialog`/`Adw.MessageDialog` 二次确认；切换出口进账号设置并确认重连 |
| 快捷设置：账号只读+修改、出口、自启、重连 | 已实现（冒烟） | 账号行只读+修改跳设置；出口 `Adw.ComboRow`；开机自启/掉线自动重连 `Adw.SwitchRow` 立即保存 |
| 在线设备折叠列表 | 已实现（冒烟） | `AdwExpanderRow` 默认折叠，按需拉取；加载中占位行；当前设备标“本机”，可下线设备带确认 |
| 最近事件 | 已实现（冒烟） | 本地轮询观察事件，最多 50 条，复制/清空；非后台事件流 |
| 设置窗三页（账号/通用/高级） | 已实现（冒烟） | `Adw.PreferencesWindow` 三页；1.5 的 `PreferencesDialog` 未使用（基线 1.4） |
| 学号/密码/出口设置 | 已实现（冒烟） | `Adw.EntryRow`/`Adw.PasswordEntryRow`，密码始终走 `password save=true`；显示凭据状态与密钥环不可用提示 |
| 自动连接与重连 | 已实现（冒烟） | 通用页开关，保存 `autoReconnect` |
| 锁屏时保持在线 | 后端不支持，已跳过 | `KeepAliveOnLock` 仅 Windows 消费，不放假开关（D9） |
| 关闭窗口行为 | 已实现（冒烟） | 无托盘降级：开启“关闭窗口时后台运行”则隐藏并 `hold` + 通知，否则退出（D12/D22） |
| 在线检查间隔 4–120 秒 | 已实现（冒烟） | `Adw.SpinRow` 带秒数说明 |
| 定时重新认证（小时/天） | 已实现（冒烟） | 开关关闭时子项隐藏；保存 `reauthenticateIntervalHours`，共享 `LoginCoordinator` 消费 |
| 同时在线设备监测/上限/上次检测/立即检测 | 已实现（冒烟） | 开关关闭时阈值与上次检测行隐藏；“立即检测”走 `probe` |
| 网络连通性检测（校内/外网目标、超时、当前入口） | 已实现（冒烟） | 目标输入回车/失焦保存；超时 1–30 秒；当前入口显示 `networkSummary` |
| 连接规则（增删改、启用、匹配、出口、排序） | 已实现（冒烟） | 高级页内嵌列表 + 模态编辑窗；上限 20；规则密码 `password ruleId` |
| 规则复制/粘贴同步 | 不做 | 后端无同步入口（D18） |
| 首次使用引导 | 不做 | 任务未要求 |
| 开机自启动 | 已实现（未编译验证） | 写入/删除 `~/.config/autostart/cn.edu.snnu.SNNUAutoLogin.desktop`（D10/D23）；Flatpak Background portal 仅文档，不实现 |
| 系统通知（Linux 新增，默认关） | 已实现（冒烟） | `ui.json` 偏好 + 轮询状态变化触发 `Gio.Notification` |
| 网络变化自动重新检测 | 后端不支持，已跳过 | 后端无重新检测命令，不监听 `Gio.NetworkMonitor`（D7） |
| 托盘（SNI/AppIndicator） | 不做 | GTK4 无 `Gtk.StatusIcon`/`Gtk.Menu`，不引新依赖；走无托盘降级（D3/D22） |
| 单实例 | 已实现（冒烟） | `Adw.Application` 使用 application_id，二次激活调用 `show_main()` |
| 凭据 libsecret | 已实现（冒烟） | 沿用 `secret-tool`；无密钥环时显示提示，不写明文 |
| 关于窗口 | 已实现（冒烟） | `Adw.AboutDialog`/`Adw.AboutWindow`；PolyForm Noncommercial 1.0 + NO CLAUDE + Fluent System Icons（MIT）署名 |
| 键盘快捷键 Ctrl+, / Ctrl+Q / Ctrl+R / Esc | 已实现（冒烟） | 窗口 action accel；Esc 由 GTK/对话框默认处理 |
| 图标替换（Linux / macOS） | 已完成（静态） | Linux hicolor 全量重命名安装；macOS 改用 `AppIcon.iconset`（D16/D30） |
| `.desktop` / AppStream metainfo | 已完成（静态校验） | 无 `desktop-file-validate` / `appstreamcli`，未用官方工具校验 |
| deb / rpm / AppImage 打包 | 脚本已完成（未实际编译） | 本机缺 .NET 10 与打包工具；只做了 mock 干跑与结构核对（§4） |
| Linux GTK 实机运行与截图 | 未完成（本机无环境） | 需 Linux + GTK4/libadwaita/Xvfb；未生成 `docs/screenshots/linux-*.png` |

## 4. 各阶段验证结果

### 4.1 本机已执行的验证

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| Python 语法 | `python -m py_compile Linux/DesktopGtk/snnuautologin_desktop/*.py Linux/DesktopGtk/tests/test_client.py Linux/DesktopGtk/tests/ui_smoke.py` | 通过（exit 0） |
| 协议测试 | `python Linux/DesktopGtk/tests/test_client.py` | 8/8 通过 |
| 界面冒烟（gi 替身，含 demo、设置三页、规则编辑、通知、后台驻留、关于） | `python Linux/DesktopGtk/tests/ui_smoke.py` | 21/21 通过 |
| 打包脚本语法 | `bash -n Linux/packaging/build.sh build_appimage.sh build_rpm.sh && bash -n Mac/packaging/build_app.sh` | 全部通过 |
| 桌面文件静态检查 | Python `configparser` 严格解析 + 键值断言 | 14 个键全部符合 D27（含 `Name[zh_CN]`、`Comment`、`Icon`、`Exec`、`Terminal=false`、`Categories=Network;`、`Keywords`、`StartupNotify=true`、`StartupWMClass`） |
| Metainfo 静态检查 | `xml.etree.ElementTree` 解析 + 字段断言 | XML 合法；`id`/`metadata_license`/`project_license`/`launchable`/`provides/binary`/`content_rating`/`release version=2.1.0`/3 个 screenshot 全部符合 D27 |
| 图标检查 | Pillow 打开全部 PNG/SVG；读取 iconset 尺寸 | Linux 9 个 PNG 尺寸与目录一致且为 RGBA，scalable/3 个 symbolic 为合法 SVG；macOS iconset 10 张 PNG 尺寸与苹果命名一致（16–1024） |
| 字符串集中检查 | AST 扫描 `snnuautologin_desktop/*.py` 非 docstring 中文字面量 | 新增/重构模块 0 处；仅既有 `client.py`（9 处协议错误）与 `snapshot.py`（2 处截图错误）保留（D20） |
| 状态图标 symbolic 检查 | 读取 `presentation.STATUS_ICONS` | 19 个候选图标名全部以 `-symbolic` 结尾 |
| C# 单文件编译 | 临时 net8.0 项目引用 `Linux/Agent/LinuxAutoStart.cs` 执行 `dotnet build` | 成功，0 警告 0 错误（仅单文件语法/类型检查，不含 `LinuxAgent.cs` 集成） |
| C# Linux Agent 构建 | `dotnet build Linux/Agent/SNNUAutoLogin.Linux.csproj` | 失败 `NETSDK1045`（本机 SDK 8.0.426 不支持 `net10.0`）；`LinuxAgent.cs` 的改动**未本机编译验证** |
| 真实 GTK 运行 | `python -c "import gi"` / 启动 `--demo` | 失败：本机无 PyGObject；**未实机运行验证**、未截图 |
| 官方校验工具 | `command -v desktop-file-validate appstreamcli` | 均不存在，**未执行官方校验** |

### 4.2 打包干跑（使用假工具，仅验证脚本结构与产物布局）

本机没有 `dotnet 10`、`dpkg-deb`、`rpmbuild`、`appimagetool`，为验证打包脚本分支编写了临时假工具（放在 `/tmp/snnu_pkgtest`，不提交），并用 `TMPDIR` 指向 POSIX 路径、模拟 `ln -s`/`find` 的 Windows 限制：

- `build.sh 2.1.0` 干跑（假 `dotnet`/`dpkg-deb`）：exit 0；产出 `snnuautologin_2.1.0_amd64.deb`、`snnuautologin-desktop_2.1.0_amd64.deb`、`SNNUAutoLogin-2.1.0-linux-x64.tar.gz`、`SHA256SUMS.txt`；AppImage 与 RPM 因缺工具按脚本逻辑打印跳过信息。捕获到的桌面包 payload 共 15 个 `usr/share` 文件：新 `.desktop`、metainfo、9 个 PNG、scalable SVG、3 个 symbolic SVG；`DEBIAN/control` 的 Depends 为新版本约束，`DEBIAN/postinst`/`postrm` 存在且为 0755；CLI launcher 软链与便携包目录结构符合预期。
- `build_appimage.sh` 干跑（假 `APPIMAGETOOL`）：exit 0；AppDir 含根级 `cn.edu.snnu.SNNUAutoLogin.desktop`、`cn.edu.snnu.SNNUAutoLogin.png`、`usr/share/applications/…`、`usr/share/metainfo/…`、`usr/share/icons/hicolor/…`（9 PNG + scalable + 3 symbolic）、`AppRun`（版本占位已替换为 `2.1.0`）与 `.DirIcon` 目标（真实环境为指向 `cn.edu.snnu.SNNUAutoLogin.png` 的软链；干跑中因 Windows 无符号链接权限仅记录为占位文件）。
- `build_rpm.sh` 干跑（假 `rpmbuild` 捕获 spec 与 payload）：exit 0；生成 2 个 RPM 占位输出；spec 含 `License`、Requires/Recommends、`%post desktop`/`%postun desktop` 与 `%files desktop` 清单；payload 含两个 launcher、后台/界面、service、新 desktop、metainfo 与全量图标。真实 `rpmbuild` 未执行（无工具）。
- 跳过/错误分支：`build_appimage.sh` 与 `build_rpm.sh` 在缺工具时 exit 0 并打印提示；缺图标目录/desktop/metainfo 时 exit 2。
- 这些干跑只证明脚本语法、参数传递、路径与产物清单正确，**不能替代真实打包**；假工具生成的 `.deb`/`.rpm`/`.AppImage` 不是可安装产物。

### 4.3 各包验证结论（阶段 5）

| 包 | 本机实际编译 | 安装到干净环境 | 内容检查 | 未验证项 |
| --- | --- | --- | --- | --- |
| deb（`snnuautologin`、`snnuautologin-desktop`） | **未实际编译**（缺 .NET 10 SDK、dpkg-deb） | **未实际验证**；仅用 mock 捕获包内路径核对 | payload 路径与依赖声明静态/干跑核对通过 | 真实 `dpkg-deb` 构建、`apt install` 依赖解析、postinst 缓存刷新、`timeout 8s xvfb-run snnuautologin-desktop` 启动 |
| rpm（`snnuautologin`、`snnuautologin-desktop`） | **未实际编译**（缺 rpmbuild、.NET 10 SDK） | **未实际验证** | spec 文本与 payload 清单用假 rpmbuild 核对 | 真实 `rpmbuild -bb`、Fedora 依赖名、`%post` 图标缓存刷新、dnf 安装卸载 |
| AppImage | **未实际编译**（缺 appimagetool、.NET 10 SDK、Linux 环境） | **未实际验证** | AppDir 布局/图标/desktop/metainfo/AppRun 版本替换用假 appimagetool 核对 | 真实 appimagetool 打包、`APPIMAGE_EXTRACT_AND_RUN=1` 启动、自带后台复制与探活、截图冒烟 |

- **截图**：`docs/screenshots/linux-*.png` **未生成**。原因：本机 Windows 无 GTK4/libadwaita/PyGObject 与显示环境，无法启动真实窗口；按任务要求不伪造截图。Metainfo 中的 3 个截图 URL 指向这些待生成文件。
- 复现命令（在 Linux 上装好 `python3-gi gir1.2-gtk-4.0 gir1.2-adw-1 fonts-noto-cjk` 与 Xvfb/dbus 后）：
  ```bash
  # 主窗口浅色/深色、设置三页、关于（demo 数据，不连后台不联网）
  snnuautologin-desktop --demo --demo-state connected --demo-color-scheme light --screenshot docs/screenshots/linux-main-light.png
  snnuautologin-desktop --demo --demo-state connected --demo-color-scheme dark --screenshot docs/screenshots/linux-main-dark.png
  snnuautologin-desktop --demo --page settings --demo-tab account --screenshot docs/screenshots/linux-settings-account.png
  snnuautologin-desktop --demo --page settings --demo-tab general --screenshot docs/screenshots/linux-settings-general.png
  snnuautologin-desktop --demo --page settings --demo-tab advanced --screenshot docs/screenshots/linux-settings-advanced.png
  snnuautologin-desktop --demo --demo-about --screenshot docs/screenshots/linux-about.png
  # 真实打包/安装冒烟（需要 Linux + .NET 10 + dpkg-dev + rpm-build + appimagetool）
  bash Linux/packaging/build.sh 2.1.0
  ```
- CI 未触发：按要求不 push，改动仍在本地分支；`.github/workflows/linux.yml` 未修改（其预置检查仍可用，但本次无法在本地运行）。

## 5. 改动文件清单（按阶段）

- 阶段 0（`0783803`）：`docs/linux-ui-decisions.md`（新增）。
- 阶段 1/2 界面（`39e4435`）：`Linux/DesktopGtk/snnuautologin_desktop/` 新增 `about.py`、`demo.py`、`dialogs.py`、`icons.py`、`notify.py`、`prefs.py`、`presentation.py`、`settings_window.py`、`strings.py`；修改 `app.py`、`window.py`；修改 `Linux/DesktopGtk/tests/ui_smoke.py`。
- 阶段 2 自启动（`eb1d192`）：新增 `Linux/Agent/LinuxAutoStart.cs`；修改 `Linux/Agent/LinuxAgent.cs`。
- 阶段 3 图标与桌面集成/打包（`72fa0ef`）：修改 `Linux/packaging/build.sh`、`Linux/packaging/build_appimage.sh`（含既有注释 `2.0.9→2.1.0` 一行随文件带入）；新增 `Linux/packaging/build_rpm.sh`、`Linux/packaging/cn.edu.snnu.SNNUAutoLogin.desktop`、`Linux/packaging/cn.edu.snnu.SNNUAutoLogin.metainfo.xml`；删除 `Linux/packaging/snnuautologin.desktop`；新增 `docs/branding/icons-v2/` 下全部 Linux/macOS 图标源与预览文件。
- 阶段 4 macOS 图标（`48361e8`）：修改 `Mac/packaging/build_app.sh`（仅图标块）。
- 阶段 5（本提交）：修改 `docs/linux-ui-decisions.md`。
- **未纳入本任务提交的既有工作区改动**（留给用户决定）：`Linux/DesktopGtk/snnuautologin_desktop/__init__.py`（2.0.9→2.1.0）、`Linux/README.md`（版本号两处）、`.github/workflows/linux.yml`（注释版本号）以及上一轮 macOS 界面与跨端版本规划相关改动。本分支 HEAD 的 `__version__` 仍是 `2.0.9`，与 metainfo 的 `2.1.0` 需由用户决定是否在推送前合入版本号提交。

## 6. 需要用户回来决定的事项

1. **版本号提交归属**：是否把工作区里已有的 2.1.0 版本号改动（`__init__.py`、`Linux/README.md`、workflow 注释等）一并提交到本分支或另开提交；当前 metainfo 已按“当前版本号 2.1.0”填写。
2. **真实打包与实机验证**：需要 Linux（Ubuntu 24.04 / Debian 13 / Fedora 40+）上的 .NET 10 SDK、`dpkg-dev`、`rpm-build`、`appimagetool` 来真实构建 deb/rpm/AppImage、安装到干净环境并跑 `--demo`/真实 GTK；同时生成 `docs/screenshots/linux-*.png` 后再提交（本次未伪造）。macOS 图标需在 macOS runner 上跑一次 `iconutil -c icns` 验证 `Mac/packaging/build_app.sh`。
3. **`LinuxAgent.cs` 未编译验证**：`LinuxAutoStart.cs` 单独编译通过，但 `LinuxAgent.cs` 集成改动需在 .NET 10 环境编译并用 `tests/LinuxCoreTests`/实机 `save-settings` 验证；如需要可先由 CI 触发。
4. **AppImage 是否必须内嵌 GTK/Python 运行库**：当前沿用系统依赖（`AppRun` 检测并提示），未把 GTK4/libadwaita/PyGObject/Python 打进 AppImage；若要完全自包含需另做方案并评估体积/兼容性。
5. **托盘与锁屏保持**：按 D3/D9 未实现托盘（无新依赖）且锁屏保持标为“后端不支持，已跳过”；如后续要支持托盘（KDE/Xfce AppIndicator）或锁屏保活，需要允许引入 GTK3/libappindicator 或修改 Shared 后端。
6. **`docs/screenshots` 旧图与 metainfo 截图**：现有 `docs/screenshots/{main-dark,main-light,settings-advanced,tray-menu}.png` 为旧界面图；是否在生成新 `linux-*.png` 后删除旧图、以及 metainfo 最终引用哪些图，需用户确认。
7. **未纳入本次提交的既有改动**：工作区其余 macOS/Windows 版本规划改动保持原样未提交（按之前“等我要求再做”的指示）；提交分支上的改动目前均未 push。

## 7. 被拒绝命令最终处理清单

| # | 命令（摘要） | 想完成什么 | 处理结果 |
| --- | --- | --- | --- |
| 1 | `wsl.exe -l -v` + `wsl.exe -e bash -lc '…'` 探测 Linux 环境 | 寻找 Linux 构建/显示环境用于阶段 5 实际编译与运行 | 被安全规则拒绝；**未绕过、未重试**；无等价可用环境，相关项目标为“未实际运行验证” |
| 2 | `wsl.exe -l -v`（再次探测） | 确认 WSL 发行版 | 被安全规则拒绝；**未绕过、未重试**；Python/.NET 版本改用不含 `wsl.exe` 的命令确认 |
