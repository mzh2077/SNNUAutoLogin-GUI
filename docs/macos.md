# macOS 端设计（SwiftUI 原生界面 + 复用 .NET 后台）

## 目标与边界

- 各平台继续使用各自的原生界面：Windows 是 WinUI 3，Linux 是 GTK4 / libadwaita，macOS 用 SwiftUI + AppKit。
- 后端不改：登录、巡检、连接规则、设备管理、设备数守卫等核心仍由 `Shared/SNNUAutoLogin.Core.csproj` 提供，macOS 只是新增一个宿主代理，协议与 Linux 端完全一致。
- 不引入第三方依赖：Swift 端只用系统自带的 Foundation、SwiftUI、AppKit、Darwin；后台只调用系统自带的 `security`、`route`、`networksetup`、`launchctl`。

## 结构

```
Mac/App (SwiftUI)
   └─ Unix 域套接字（4 字节大端长度 + JSON，与 Linux 相同）
        ▲
Mac/Agent (.NET 8 控制台，引用 Shared 核心)
   ├─ MacCredentials   设置读写 + 钥匙串
   ├─ MacNetworkAccess route / networksetup 识别接入方式与 SSID
   └─ LaunchAgentService 登录项 plist + launchctl
```

核心代码路径与 Linux 端一一对应：

| 关注点 | Linux | macOS |
| --- | --- | --- |
| 配置目录 | `$XDG_CONFIG_HOME/snnuautologin` | `~/Library/Application Support/SNNUAutoLogin` |
| 套接字 | `$XDG_RUNTIME_DIR/snnuautologin/agent.sock` | `~/Library/Application Support/SNNUAutoLogin/agent.sock` |
| 密码保存 | `secret-tool`（libsecret） | `/usr/bin/security` 读写登录钥匙串 |
| 接入识别 | `ip route get` + `nmcli` | `route -n get` + `networksetup -listallhardwareports` / `-getairportnetwork` |
| 自启动 | `systemctl --user enable` | `~/Library/LaunchAgents/cn.edu.snnu.snnuautologin.plist` + `launchctl bootstrap` |
| 界面 | Python + GTK4 / libadwaita | SwiftUI + AppKit（菜单栏用 `MenuBarExtra`） |

为了让界面和后台在开发时也能共用临时目录，macOS 后台与 Swift 客户端都识别 `SNNUAUTOLOGIN_HOME` 环境变量；未设置时使用上面的 Application Support 路径。

## 协议

与 `Linux/Client/AgentClient.cs`、`Linux/DesktopGtk/snnuautologin_desktop/client.py` 相同：

- 一次连接一问一答，先写 4 字节大端无符号长度，再写 UTF-8 JSON；单条消息上限 1 MiB。
- 命令：`status`、`settings`、`save-settings`、`unlock`、`password`、`login`、`captcha`、`captcha-refresh`、`captcha-submit`、`devices`、`device-offline`、`disconnect`、`probe`、`guard-reconnect`。
- JSON 字段为 camelCase，枚举用字符串（`Online`、`Wireless`、`Wifi...` 等，与 `System.Text.Json` 的 Web 默认值和 `JsonStringEnumConverter` 一致）。

Swift 侧用 `AgentRequest` / `AgentReply` 解码，`AppSettings`、`ConnectionRule` 的编解码字段名与 C# 属性一致；C# 计算属性 `CredentialKey` 只出现在回包中，重新提交时忽略即可。

## SwiftUI 界面

- 侧栏 `NavigationSplitView` 四页：连接、规则、设备、设置，另有菜单栏图标（`MenuBarExtra`）。
- 界面通过 `AppModel` 每 3 秒轮询 `status`；后台 `networkVersion` 变化时清空设备列表和验证码缓存，和 Linux 端逻辑一致。
- 设置保存：先发 `save-settings`（带 `settingsVersion` 做乐观并发校验），成功后再按需发 `password` 命令；失败时处理「重新加载」提示。
- 规则编辑：新建时生成小写 UUID 作为规则 `id`，`passwordRef` 同步写成该 `id`；规则密码走 `password` 命令的 `ruleId`。
- 验证码：后台把 PNG 字节按 base64 放在 `captcha` 字段，Swift 用 `Data(base64Encoded:)` + `NSImage(data:)` 显示。
- 应用启动时如果后台套接字连不上，`AgentLauncher` 会尝试拉起 `.app` 内嵌的 `Contents/Resources/agent/snnuautologin`。

## 平台差异与已知限制

1. **SSID 需要定位权限**：macOS 10.15 起读取 Wi-Fi 名称需要定位权限。`Info.plist` 里带了 `NSLocationWhenInUseUsageDescription`，但第一次可能仍拿不到 SSID（`networksetup -getairportnetwork` 返回 `<redacted>` 或空）。此时 `MacNetworkAccess` 把 SSID 视为不可靠，规则匹配退回「无线（任意）」或默认账号，不会报错。
2. **钥匙串用命令行读写**：原型通过 `/usr/bin/security add-generic-password -w` 保存，密码会短暂出现在进程参数里。后续可以换成 `Security.framework` 的 `SecItemAdd` / `SecItemCopyMatching`，接口层 `MacCredentials` 不用动。
3. **登录项路径**：`LaunchAgent` plist 里写的是当前运行的可执行文件路径。把 `.app` 拖到别的位置后，需要重新保存一次自启动设置，或者先关闭再打开自启动。
4. **签名与公证**：打包脚本目前做 ad-hoc 签名（`codesign --sign -`），只适合本机运行。正式分发需要 Developer ID Application 证书、hardened runtime（.NET 运行时需要允许 JIT 的 entitlement）和 Apple 公证，否则 Gatekeeper 会拦截。
5. **退出界面不等于停止后台**：和 Linux 桌面端一样，关闭窗口后后台继续运行；需要彻底退出时用菜单栏或手动结束 `snnuautologin agent`。
6. **设备数守卫 / 巡检**：完全复用 Shared 核心，后台逻辑与 Windows、Linux 相同。macOS 上只替换了接入识别与启动方式，没有改状态机。

## 验证方式

GitHub Actions 的 `macos-15` 工作流（`.github/workflows/macos.yml`）会：

1. 用 .NET 8 构建 `Mac/Agent`，在 macOS 上启动后台，通过 Python 脚本走真实 Unix 套接字验证 `status`、`settings`、`save-settings` 和旧 `settingsVersion` 拒绝逻辑；
2. 运行 `swift test`（协议编解码与缺省字段）；
3. 运行 `bash Mac/packaging/build_app.sh` 打出 `.app` / zip，检查可执行文件、`Info.plist`、校验和与签名。

本机没有 macOS 环境时只能验证 .NET 后台能编译、脚本语法正确，Swift 需要用上面的 macOS CI 实机编译后才算通过。

## 后续可做

- 用 `Security.framework` 替换 `security` 命令，避免密码出现在进程参数里。
- 用 `SMAppService`（macOS 13+）替代手写 LaunchAgent plist，便于 App 沙盒与签名分发。
- 正式发布时加 Developer ID 签名、公证和 Universal Binary（arm64 + x64）。
- 如果以后想把 macOS 客户端也接入 Linux 的同一套测试脚本，可以复用 `Mac/Agent/tests/smoke.py` 和 `AgentClient` 的线格式测试。
