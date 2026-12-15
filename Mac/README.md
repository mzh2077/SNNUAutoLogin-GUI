# SNNUAutoLogin macOS 客户端

macOS 端使用 SwiftUI 写原生界面，后台仍然复用仓库里的 .NET 核心（`Shared/SNNUAutoLogin.Core.csproj`），不改动 Windows 与 Linux 的现有代码和协议。

- `Mac/Agent/`：macOS 后台代理，监听 Unix 域套接字，协议与 Linux 端一致（4 字节大端长度 + UTF-8 JSON）。
- `Mac/App/`：SwiftPM 工程。`SNNUAutoLoginKit` 负责协议模型与 Unix 套接字客户端，`SNNUAutoLoginMac` 是 SwiftUI 应用。
- `Mac/packaging/`：把 SwiftUI 可执行文件和自包含的 .NET 后台打成一个 `.app`，并生成压缩包。

详细设计、平台差异和已知限制见 [docs/macos.md](../docs/macos.md)。

## 本机直接跑

需要 macOS 13+、Xcode / Swift 5.9+、.NET 8 SDK。

```bash
# 1. 构建后台
dotnet build Mac/Agent/SNNUAutoLogin.Mac.Agent.csproj -c Release

# 2. 启动后台（界面检测不到套接字时也会自己拉起）
export SNNUAUTOLOGIN_HOME="$(mktemp -d)"
dotnet run --project Mac/Agent -c Release -- agent

# 3. 另开终端构建并运行界面
swift run --package-path Mac/App SNNUAutoLoginMac
```

## 测试与打包

```bash
python3 Mac/Agent/tests/smoke.py "$SNNUAUTOLOGIN_HOME/agent.sock"   # 后台协议冒烟
swift test --package-path Mac/App                                 # 协议模型测试
bash Mac/packaging/build_app.sh                                    # 生成 .app 与 zip
```

产物在 `artifacts/macos/`：`SNNUAutoLogin.app`、`SNNUAutoLogin-<版本>-macOS-<架构>.zip` 和 `SHA256SUMS.txt`。CI 见 `.github/workflows/macos.yml`。

`.app` 里的后台可执行文件位于 `Contents/Resources/agent/snnuautologin`，界面启动时找不到后台会自动拉起它。退出界面不会停掉后台；需要彻底退出可执行 `pkill -f 'snnuautologin agent'`，或在系统设置里关闭登录项。
