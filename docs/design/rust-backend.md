# Rust 后端接入说明（experiment/rust-backend）

## 目标

Windows 前端保持原架构不变：`Windows/` 下的 XAML、ViewModel、`AppRuntime` 一行不改，`Shared` 对外的公开类型与成员签名也不变。后端逻辑逐步下沉到 Rust，通过 C ABI 进程内调用；原生库不可用时回退到原有 C# 实现。

## 调用链

```
Windows (WinUI 3 / AppRuntime)
        │  原有公开 API，签名不变
        ▼
Shared/*.cs（门面 + C# 回退）
        │  RustBackend.cs：P/Invoke（UTF-8 JSON / C 字符串）
        ▼
Shared/RustBackend → cargo → snnu_core.dll
```

- Rust 侧只做纯逻辑，不直接操作窗口、网络句柄或凭据。
- 返回字符串统一为 UTF-8 JSON 或空串，C# 用 `Marshal.PtrToStringUTF8` 读取后调用 `snnu_core_free` 释放。
- 所有导出函数都用 `catch_unwind` 兜底，避免 Rust panic 跨 FFI 终止进程。
- Windows 构建时由 `Shared/SNNUAutoLogin.Core.csproj` 的 `BuildRustBackend` 目标先跑 `cargo build --release`，并把 `snnu_core.dll` 作为内容项复制到引用 Core 的项目输出目录。
- 非 Windows 平台跳过 cargo 构建，`RustBackend.IsAvailable == false`，现有 C# 实现继续工作。

## 已迁到 Rust 的部分

| 模块 | C# 入口 | Rust |
| --- | --- | --- |
| 在线设备表格解析、强制下线 / 断开地址拼接 | `DeviceListParser` | `device_list.rs` |
| 登录页表单 / 隐藏域 / 验证码识别 | `PortalClient.ParseLoginPage` | `portal_parse.rs` |
| 状态页 iframe、在线账号 / IP / 登录时间提取 | `PortalClient.ExtractDeviceFrameUrl` / `ExtractOnlineFields` | `portal_parse.rs` |
| 门户错误文案提取 | `PortalClient.ExtractError` | `portal_parse.rs` |
| 连接规则单条校验（匹配方式、SSID、账号、唯一性） | `ConnectionRuleSet.Validate` | `rules.rs` |
| HTML 实体解码（内部共用） | — | `html.rs` |

`BackendInfo.Active` 会返回 `rust` 或 `csharp`，`tests/DeviceListTests/RustBackendTests.cs` 在 Windows 上断言实际走到 Rust。

## 还没迁的部分

登录编排状态机（`LoginCoordinator`）、HTTP 传输与 Cookie 隔离（`PortalClient` 网络部分）、设备管理、同时在线设备守卫、断网换 Wi-Fi、外网探测、规则同步合并、凭据 / DPAPI 和所有 Windows 平台服务（托盘、锁屏、网络监听、自启）仍在 C#。

## 构建与验证

需要 Rust 工具链（`cargo` 在 `PATH` 里，或默认从 `%USERPROFILE%\.cargo\bin\cargo.exe` 查找；也可用 `-p:RustCargoCommand=...` 指定）。

```bash
# Rust 侧单测
cd Shared/RustBackend && cargo test

# Windows 侧全量测试（与 CI 一致）
for p in AgentHostTests StartupTests CredentialTests DeviceListTests GuardTests \
         WindowBehaviorTests PortalDiagnosticsTests ViewModelTests; do
  dotnet test tests/$p -c Release
done

# 前端构建（验证原 WinUI 工程未受影响，且输出目录带上 snnu_core.dll）
dotnet build Windows/SNNUAutoLogin.csproj -c Release -p:Platform=x64
```
