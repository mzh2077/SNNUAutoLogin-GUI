# Linux 桌面端界面优化：调查、决定与验证记录

本文件记录 2026-12-18 对 `Linux/` 桌面端（GTK4 + libadwaita）做界面重构、功能对齐、图标替换和打包补全时的调查结论、保守决定、被跳过的项目以及验证结果。执行分支：`feature/linux-ui`（未 push）。

## 1. 阶段 0 调查结论

### 1.1 技术栈与结构

- 语言：Python 3（包 `snnuautologin_desktop`，位于 `Linux/DesktopGtk/`）；界面用 PyGObject 调 GTK4 + libadwaita。
- 版本声明：启动时 `gi.require_version("Gtk", "4.0")` 与 `gi.require_version("Adw", "1")`，没有 GTK3 分支。
- application_id：`cn.edu.snnu.SNNUAutoLogin`（`app.py` 的 `APP_ID`）。
- 现有界面：`window.py` 是单个 `Adw.ApplicationWindow`，四个 `Adw.ViewSwitcher` 标签页（连接 / 规则 / 设备 / 设置），顶部 `Adw.HeaderBar` + `Adw.ToolbarView`、`Adw.Banner`、`Adw.ToastOverlay`；无独立设置窗口、无 `AdwClamp`、无 `AdwExpanderRow`、无关于窗口以外的二级窗口。
- 托盘：现有代码没有托盘实现；GTK4 已移除 `Gtk.Menu`/`Gtk.StatusIcon`，项目也没有 GTK3 绑定或 libappindicator 依赖。
- 与后台通信：Unix 域套接字 `$XDG_RUNTIME_DIR/snnuautologin/agent.sock`，一问一答，4 字节大端长度 + UTF-8 JSON，上限 1 MiB，客户端超时 80 秒；`client.py` 只依赖标准库，阻塞调用放在 `worker.py` 的单线程队列里，结果通过 `GLib.idle_add` 回到主循环。
- 后台（`Linux/Agent/`，C#/.NET 10，复用 `Shared/SNNUAutoLogin.Core.csproj`）可用命令：
  `status`、`settings`、`save-settings`、`unlock`、`password`、`login`、`captcha`、`captcha-refresh`、`captcha-submit`、`devices`、`device-offline`、`disconnect`、`probe`、`guard-reconnect`。
- 后台 `AgentStatus` 字段：`state`、`detail`、`effectiveRule`、`network`、`networkVersion`、`port`、`guard`、`awaitingCaptcha`、`canAuthenticate`、`credentialStatus`。**没有** `ip`、`connectedDuration`、`nextCheck`、`portalDown` 字段；`PortalDown` 在 Windows 端也是靠 `detail` 是否包含 `Portal` 或 `超时` 推导的（`LoginCoordinator.IsPortalDownMessage`），Linux 沿用同一判定。
- 凭据：`LinuxCredentials` 通过 `secret-tool` 读写 Secret Service（`application snnuautologin`），`settings.json` 不存密码；没有 `DBUS_SESSION_BUS_ADDRESS` 时只保留在后台进程内存并返回“密钥环不可写，密码仅保留在当前后台进程。”。
- 自启动：现有 `save-settings` 在 `autoStart` 变化时调用 `systemctl --user enable/disable snnuautologin.service`，不是 autostart .desktop。
- 锁定保持：`AppSettings.KeepAliveOnLock` 只有 Windows 端（`Windows/AppRuntime.cs`）消费，Linux/Shared 没有任何读取它的代码。
- 定时重新认证：`AppSettings.ReauthenticateIntervalHours` 由共享的 `LoginCoordinator` 消费，Linux 后台可用 `save-settings` 持久化。
- 通知：没有后台事件流/回调，只能由界面在轮询 `status` 时比较前后状态触发。

### 1.2 现有打包与桌面集成

- `Linux/packaging/build.sh`：`dotnet publish` Linux 自包含 CLI → 两个 `.deb`（`snnuautologin`、`snnuautologin-desktop`）→ 便携 tar.gz → 调用 `build_appimage.sh`（有 appimagetool 时）→ `SHA256SUMS.txt`。
- **没有 rpm 打包**；现有只有 deb + tar.gz + AppImage。
- 现有 `.desktop`：`Linux/packaging/snnuautologin.desktop`，文件名与 `Icon=snnuautologin` 都不是 application_id，缺 `Comment`、`Keywords`、`StartupNotify`。
- 没有 AppStream metainfo 文件。
- 旧图标引用：`build.sh` 和 `build_appimage.sh` 安装 `Windows/Assets/app_256.png` 为 `snnuautologin.png`；`app.py` 用 `Gtk.Window.set_default_icon_name("snnuautologin")`；关于窗口 `application_icon="snnuautologin"`。
- 现有依赖声明（desktop deb）：
  `snnuautologin (= version), python3 (>= 3.10), python3-gi (>= 3.42), gir1.2-gtk-4.0 (>= 4.10), gir1.2-adw-1 (>= 1.2), gir1.2-pango-1.0, librsvg2-common`，Recommends `fonts-noto-cjk`。
- CLI deb 依赖：`libc6 (>= 2.35), libgcc-s1, libstdc++6, libicu74 | libicu76, libssl3t64, zlib1g, iproute2`，Recommends `libsecret-tools`，Suggests `network-manager`。
- AppImage：内含自包含后台与 Python 界面源码；`AppRun` 检查 `python3`、GTK4/Adw GI 绑定，探活/拉起自带后台，设置 `XDG_DATA_DIRS`/`PYTHONPATH`；内置 `.desktop` 文件名为 `cn.edu.snnu.SNNUAutoLogin.desktop`，但 `Icon=cn.edu.snnu.SNNUAutoLogin` 对应的图标仍是 `app_256.png` + `snnuautologin.png`。
- 现有测试：`tests/test_client.py`（帧格式，纯离线）、`tests/ui_smoke.py`（替换 `gi` 的 Python 级冒烟）、`tests/fake_agent.py`（假后台）、`tests/capture.sh`（自渲染截图）、`tests/LinuxCoreTests`（C#，Linux 上跑）。

### 1.3 目标发行版与 GTK/libadwaita 版本

以“现有代码已经依赖 libadwaita 1.4 控件（`Adw.ToolbarView`、`Adw.SwitchRow`、`Adw.SpinRow`、`Adw.PasswordEntryRow`）”为前提，保守选择支持基线：

| 发行版 | GTK4 | libadwaita | 结论 |
| --- | --- | --- | --- |
| Ubuntu 24.04 LTS | 4.14 | 1.5 | 支持（现有 CI 发行版） |
| Debian 13 | 4.18 | 1.7+ | 支持（现有 CI 发行版） |
| Fedora 40+ | 4.14 | 1.5 | 支持（README 已有口径） |
| Ubuntu 22.04 | 4.6 | 1.1 | **不支持**：缺 ToolbarView/SwitchRow/SpinRow 等，现有代码本来也跑不起来 |
| Debian 12 | 4.8 | 1.2 | **不支持**：同上 |

据此：

- deb 依赖最低版本改为 `gir1.2-gtk-4.0 (>= 4.12)`、`gir1.2-adw-1 (>= 1.4)`。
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
   处理结果：未完成。改用未触犯规则的分开查询确认本机 Windows 有 Python 3.13.14（含 PyYAML、Pillow）和 .NET SDK 8.0.426，没有 Docker/Podman；`wsl.exe` 文件存在但不再尝试调用。因此 Linux 包未在本机实际编译，GTK 界面未实机运行。

2. 完整命令：
   ```bash
   cd "C:/Users/pc/WorkBuddy/2026-10-17-21-51-40/SNNUAutoLogin" && python --version 2>&1; echo "---"; which python python3 dotnet 2>/dev/null; echo "---"; wsl.exe -l -v 2>&1 | head -10
   ```
   想完成什么：确认本机 Python/dotnet，并列出 WSL 发行版。
   为什么需要：同上，寻找可用的 Linux 构建与显示环境。
   处理结果：未完成。Python 与 dotnet 版本已用不含 `wsl.exe` 的单独命令确认；未再调用 WSL。

### 1.5 本机环境结论

- 本机是 Windows，Git Bash；有 Python 3.13.14 与 .NET SDK 8.0.426。
- 没有可在本机运行的 Linux 容器/WSL 入口（`wsl.exe` 调用被安全规则拒绝，未绕过），也没有 `dpkg-deb`、`rpmbuild`、`appimagetool`、`xvfb-run`、`desktop-file-validate`、`appstreamcli`、`ar`、`xz`。
- Linux 后台项目目标框架为 `net10.0`，本机 SDK 8 无法发布；因此三种包在本机都**未能实际编译**，只能在 Linux CI（Ubuntu 24.04 / Debian 13 容器，.NET 10）里构建，或之后由用户在 Linux 机器上构建。
- 界面验证：只能用 `--demo` 假数据 + 本机 Python 3.13 的 `gi` 替身测试做 Python 级冒烟；无法启动真实 GTK、无法截图（不伪造截图）。

## 2. 决定记录（按阶段补充）

### 阶段 0/1 设计决定

- D1 分支与提交：在 `feature/linux-ui` 上按阶段提交，不 push，不触碰既有未提交的 macOS/版本号改动（只显式 `git add` 本任务文件）。
- D2 仅改 `Linux/`、`docs/`、新增图标资源和阶段 4 指定的 `Mac/packaging/build_app.sh` 图标块；不改 `Shared/`、`Windows/`、`Mac/` 的 Swift 逻辑。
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

## 3. 功能对照表（Windows ↔ Linux）

> 最终状态在阶段 2 完成后定稿；下表为阶段 0 调查结果，随实现推进更新。

| 功能 | Linux 现状（调查） | 计划/最终状态 |
| --- | --- | --- |
| 主状态 5 种与主按钮联动 | 已有（7 种内部状态，文案较旧） | 阶段 1 对齐 Windows 文案与 5 状态 |
| 状态详情（账号 / 出口 / IP / 时长 / 下次检查） | 部分（接入方式 / 规则 / 凭据） | 账号/出口已有；IP/时长/下次检查后端不支持，隐藏 |
| 主按钮 立即连接/重新登录/重新检测 | 已有“登录” | 阶段 1 改为动态主按钮；重新检测仅刷新状态（后端无命令） |
| 验证码输入与刷新 | 已有 | 保留并改为新布局（需要验证码卡片） |
| 更多操作（刷新状态/切换出口/断开） | 已有独立按钮，无确认 | 阶段 2 主按钮旁菜单 + 断开二次确认；切换出口由快捷设置带确认完成 |
| 快捷设置：账号只读+修改、出口、自启、重连 | 部分（无只读账号/修改） | 阶段 1 |
| 在线设备折叠列表 | 已有独立页 | 阶段 1 改为 AdwExpanderRow + 固定占位 |
| 最近事件 | 缺失 | 阶段 1 本地观察事件（非后台事件流） |
| 设置窗三页（账号/通用/高级） | 已有单页四标签 | 阶段 1 重构为 AdwPreferencesWindow 三页 |
| 学号/密码/出口设置 | 已有（旧标签） | 阶段 1 对齐 Windows 文案；密码始终写密钥环并显示凭据状态 |
| 自动连接与重连 | 已有 | 阶段 1；锁屏保持后端不支持，跳过 |
| 关闭窗口行为 | 缺失（GTK 默认退出） | 阶段 2 后台运行 + 通知 |
| 在线检查间隔 4–120 秒 | 已有（SpinRow） | 阶段 1 SpinRow 带数值 |
| 定时重新认证（小时/天） | 缺失 | 阶段 1 实现，依据共享 `LoginCoordinator` 字段 |
| 同时在线设备监测/设备数上限/上次检测/立即检测 | 部分（无上次检测、定时、阈值文案） | 阶段 1，开关关闭时子项隐藏 |
| 网络连通性检测（校内/外网/超时/当前入口） | 部分（仅有校内地址、外网地址、超时，未对齐） | 阶段 1 对齐文案 |
| 连接规则（增删改、启用、匹配方式、出口） | 已有但为旧单页表单（无上移下移） | 阶段 1 高级页内嵌规则列表/编辑；复制粘贴同步不做（无后端入口） |
| 首次使用引导 | 缺失 | 不新增（任务未要求） |
| 开机自启动 | `systemctl --user enable` | 阶段 2 改为 `~/.config/autostart/<application_id>.desktop` |
| 系统通知（Linux 新增，默认关） | 缺失 | 阶段 2 界面观察状态变化发送 |
| 网络变化自动重新检测 | 后端无重新检测命令 | 后端不支持，已跳过 |
| 托盘（SNI/AppIndicator） | 无 | 不做（GTK4 无 Gtk.Menu，不引入新依赖），统一无托盘降级 |
| 单实例 | Gtk.Application application_id 已有 | 保留并验证再次启动激活已有窗口 |
| 凭据 libsecret | 已有 | 保留；无密钥环时提示 |
| 关于窗口 | 已有（MIT 许可文案错误） | 阶段 1 改为 PolyForm Noncommercial 1.0 + Fluent 图标署名 |
| 键盘快捷键 Ctrl+, / Ctrl+Q / Ctrl+R / Esc | 部分（Ctrl+R 刷新、Ctrl+Q） | 阶段 2 补齐 |

## 4. 各阶段验证结果

（阶段完成后补充）

## 5. 需要用户回来决定的事项

（阶段完成后补充）
