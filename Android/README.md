# 陕师大校园网登录 Android 原型

连接校园 Wi-Fi 后，输入学号和密码，选择出口并点击登录。若门户要求图形验证码，界面会显示图片，支持换一张和手动提交。Android 端直接引用共享核心工程 [`Shared/SNNUAutoLogin.Core.csproj`](../Shared/SNNUAutoLogin.Core.csproj) 中的 `PortalClient` 与 `PortalPortDiscovery`，同步支持门户接入端口动态发现、会话隔离与跳转范围校验；学校门户使用明文 HTTP，请仅在可信的校园网络上测试。

原型只支持前台手动登录。密码仅在当前界面中使用，不保存到磁盘。后台重连和开机启动尚未实现。

## 本地构建

安装 .NET 8 SDK、Android 工作负载及其对应的 Android SDK 和 JDK。进入 `Android` 目录后运行：

```powershell
dotnet workload install android
dotnet publish SnnuAndroid.csproj -c Release -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

如需生成本地调试包，可运行：

```powershell
dotnet build SnnuAndroid.csproj -c Debug -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true
```

如未自动找到 Android SDK 或 JDK，可向命令传入 `-p:AndroidSdkDirectory=...` 和 `-p:JavaSdkDirectory=...`。

## 自动构建 APK（GitHub Actions）

[`.github/workflows/android.yml`](../.github/workflows/android.yml) 定义了 **Android APK** 自动构建工作流：

- **自动触发**：当 `Android/**`、`Shared/**`、`Windows/Services/**`、`Windows/SNNUAutoLogin.csproj` 或 `.github/workflows/android.yml` 发生 `push` 或 `pull_request` 时自动运行；也支持在 GitHub Actions 页面通过 **Run workflow**（`workflow_dispatch`）手动触发，并可指定 `version` 和 `configuration`（`Release` / `Debug`）。
- **构建与校验**：先运行共享核心测试 `tests/PortalDiagnosticsTests`，再使用 `dotnet publish` 生成自包含 APK，并通过 `apksigner` 和 `aapt2` 校验签名、包名及 `INTERNET` 权限。
- **签名配置**：默认使用 Android 调试证书签名；如果在仓库 Secrets 中配置了 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD`，Release 构建会自动使用正式签名证书。
- **产物下载**：构建完成后，在运行记录的 **Artifacts** 中下载 `SNNUAutoLogin-Android-<version>`，解压后包含 `SNNUAutoLogin-<version>-android.apk`（Debug 配置为 `-android-debug.apk`）及用于校验的 `SHA256SUMS.txt`。真机安装和校园网认证仍需实际验证。
