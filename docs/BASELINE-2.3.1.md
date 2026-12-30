# v2.3.1 稳定基线（重构前）

本文记录 2.3.1 的行为契约与发布验证方式，不是下一版架构设计。当前分支仍以验证结果为发布条件。

## 架构与依赖
- Windows WinUI 3：`AppRuntime` 管理共享引擎、窗口/托盘、SessionGuard/StayAwake、NetworkWatch、WindowsWifiSwitcher；旧 Wi-Fi 规则连接器也必须拿共享恢复租约。凭据由 CredentialStore 持久化（DPAPI）。
- Android：`SnnuRuntime` 进程级单例，MainActivity、MonitorService、开机广播、快捷磁贴使用同一实例；AndroidCredentials 使用 Keystore，网络适配器选择 Wi-Fi 并绑定进程。前台服务受 OS、OEM 和权限约束。
- Linux：GTK Python 桌面和 CLI 经用户独占 Unix socket 访问 LinuxAgent；AgentHostServer 管理引擎与协议。Secret Service/密钥环、NetworkManager、systemd --user 是平台边界。
- macOS：SwiftUI 前端通过 Unix socket 使用 MacAgent/AgentHostServer；Keychain、networksetup、LaunchAgent 是平台边界。
- Shared：AutoLoginEngine 组装 ProfileResolver、PortalPortDiscovery、PortalClient、LoginCoordinator、DeviceManager、DeviceGuardService、WifiFailoverService、ExternalConnectivityMonitor、RecoveryJournal，平台宿主不能复制独立认证状态机。

## 必须保留的可观察行为
1. 自动认证按接入规则选择账号/出口/端口；网络变化失效旧档案/设备列表/验证码。门户不可达而外网正常不自动拆除连接。
2. 无人值守独立外网探测：主目标失败再探测备用，至少两个独立目标、连续三轮确认才可自动断开重认证；冷却至少五分钟，记录必须先落盘。文件损坏/落盘失败禁止破坏性外网恢复，仍允许手动认证。
3. 登录、守卫、故障转移、Windows 旧 Wi-Fi 自动连接器通过一个恢复租约避免并发拆网；手动操作明确处理冲突。验证码等待不自动刷新或改网。
4. 维护暂停保留一小时、到期自动恢复；禁止启动新自动恢复，但已发起的 Wi-Fi 关联应通知认证协调器，且不再切换下一个网络。锁屏/停止后台时同时暂停协调器、守卫和故障转移；手动操作仍由自身前置条件保护。
5. 恢复日志限 200 条，仅保存状态、固定事件和时间；不得保存密码、学号、SSID 或门户响应。历史与冷却跨进程保留，JSON 格式大小有界。
6. 用户态自动启动与系统权限是不同能力；不宣称所有平台均支持未登录开机认证或系统级重启。
7. Agent IPC 保持请求/响应 JSON 字段与旧客户端兼容，socket 仅用户私有。设置写入须保留版本并发校验，密码不应进入 JSON 状态/诊断日志。

## 回归验证矩阵
- Windows：StartupTests、CredentialTests、DeviceListTests、GuardTests、WindowBehaviorTests、ViewModelTests、PortalDiagnosticsTests、AgentHostTests、Core format；发布检查 installer、portable、依赖、UI/图标、安装卸载。
- Linux：AgentHostTests、LinuxCoreTests、GTK Python tests、打包脚本语法；Ubuntu 24.04/Debian 13 编译、安装及卸载、AppImage、Ubuntu 26.04 兼容安装。
- macOS：Unix socket smoke、Swift unit tests、.app bundle/codesign/checksum。
- Android：共享核心回归、API 34 编译、APK 签名和版本号、SHA-256 校验；实际设备安装/后台限制须额外确认。
- Release 候选：同仓库 PR 标记 release-validation 执行完整打包检查（PR Android 不使用发布密钥）；合并后的 main 对最终提交再生成正式资产。发布资产必须由 tag 指向的同一成功提交生成；不能只匹配版本名。

## 下一版技术债务（不在本次重构）
- .NET 8 项目与 Android Xamarin 依赖的迁移、原生 SDK/目标 OS 兼容性，需专门升级测试。
- AutoLoginEngine 的服务装配、生命周期与租约 API 仍需显式化；日后统一优先级、自动触发与手动操作策略。
- DeviceGuard/Wi-Fi 轮换的跨进程冷却/失败预算、完整历史查看，以及跨平台设置/状态 UI 的一致性需补齐。
- Windows 用户登录前服务、Linux linger/密钥环未解锁、macOS LoginWindow/FileVault、Android OEM 省电/开机限制尚无统一的保障；系统级重连/自动重启尚未实现。
- Android Beta 的历史资产使用调试签名，CI runner 可能生成不同证书；跨版本覆盖安装可能失败并需要卸载（丢失本地设置和凭据）。配置长期维护的正式签名密钥前不得承诺无损升级。APK 的 v1 与 v2 签名需同时验证；v1 对某些 AndroidX META-INF 元数据的警告不得误报为全包 v2 校验失败。
- Linux/macOS 自包含裁剪、Android 发布混淆/裁剪、密钥环/证书访问需保留发布产物测试，不能只用 debug build 替代。
- WinUI 生命周期仍有较多 best-effort 异常边界；重构时先补单元/集成测试再减少吞异常。GTK、SwiftUI、Android 与 Windows 的 UI 状态呈现仍有重复。
- 校园网真实门户、验证码、网络抖动、远程长时间在线与各平台真实设备升级须实机验证；CI 无法覆盖这些故障注入的完整物理场景。

## 对重构的约束
先建立上述行为用例和现有配置迁移测试，再重组模块；避免把门户状态与外网可达性合并，也不要把恢复动作拆成多个独立无协调循环。维护暂停与人工控制必须优先于自动破坏性操作。
