using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.AgentHost;

/// <summary>
/// Linux 与 macOS 共用的 Unix 域套接字后台宿主：
/// 统一管理目录权限校验、单实例文件锁、连接受理与并发限流、15 条命令路由与核心引擎协调。
/// </summary>
public sealed class AgentHostServer : IAsyncDisposable
{
    private readonly IPlatformAgent _platform;
    private readonly AutoLoginEngine _engine;
    private readonly Dictionary<string, OnlineDevice> _deviceTokens = new(StringComparer.Ordinal);
    private readonly object _deviceTokensGate = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _connectionSlots = new(16, 16);
    private readonly bool _autoStart;
    private bool _credentialsLoaded;
    private Guid _settingsVersion = Guid.NewGuid();

    public AgentHostServer(IPlatformAgent platform, bool autoStart, PortalClient? portal = null)
    {
        _platform = platform;
        _autoStart = autoStart;
        _engine = new AutoLoginEngine(
            platform.Credentials,
            platform.Network,
            EventDispatcher.Inline,
            allowDefaultRulePassword: false,
            launchedAtStartup: autoStart,
            guardLog: null,
            portal: portal,
            wifiSwitcher: _platform.WifiSwitcher,
            recoveryJournalPath: _platform.RecoveryJournalPath);
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public async Task RunAsync(CancellationToken ct)
    {
        string directory = _platform.RuntimeDirectory;
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
            || (File.GetUnixFileMode(directory) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("运行目录必须由当前用户独占");

        using var instance = new FileStream(Path.Combine(directory, "agent.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        string path = _platform.SocketPath;
        File.Delete(path);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(12);
            await _platform.Credentials.LoadAsync(ct).ConfigureAwait(false);
            await _platform.Network.InitializeAsync(ct).ConfigureAwait(false);
            _credentialsLoaded = true;
            _engine.Coordinator.SetStartupLogin(_autoStart && _platform.Credentials.Settings.AutoStart);
            _engine.Start();
            using var watcherStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = _platform.Network.WatchAsync(NetworkChanged, watcherStop.Token);
            var activeConnections = new List<Task>();
            var connectionsGate = new object();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _connectionSlots.WaitAsync(ct).ConfigureAwait(false);
                    Socket connection;
                    try
                    {
                        connection = await listener.AcceptAsync(ct).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        _connectionSlots.Release();
                        await Task.Delay(50, ct).ConfigureAwait(false);
                        continue;
                    }
                    catch
                    {
                        _connectionSlots.Release();
                        throw;
                    }

                    Task task = Task.Run(async () =>
                    {
                        try
                        {
                            using (connection)
                                await ServeAsync(connection, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _connectionSlots.Release();
                        }
                    }, CancellationToken.None);

                    lock (connectionsGate)
                    {
                        activeConnections.RemoveAll(t => t.IsCompleted);
                        activeConnections.Add(task);
                    }
                }
            }
            finally
            {
                await watcherStop.CancelAsync().ConfigureAwait(false);
                Task[] pending;
                lock (connectionsGate) pending = [.. activeConnections];
                try { await Task.WhenAll(pending).ConfigureAwait(false); } catch { }
                await watcher.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { File.Delete(path); }
    }

    private void NetworkChanged() => _engine.NotifyNetworkChanged(invalidateAccess: false);

    private async Task ServeAsync(Socket connection, CancellationToken ct)
    {
        using var stream = new NetworkStream(connection);
        AgentReply response;
        try
        {
            AgentRequest request;
            using (var readBudget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readBudget.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    request = await AgentFrameCodec.ReadAsync<AgentRequest>(stream, readBudget.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            using var requestBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestBudget.CancelAfter(TimeSpan.FromSeconds(70));
            try
            {
                response = await DispatchAsync(request, requestBudget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                response = new(false, "操作超时");
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            response = new(false, ex.Message);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{_platform.LogTag}] 处理请求异常：{ex}");
            response = new(false, "后台处理请求失败");
        }
        try
        {
            using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeBudget.CancelAfter(TimeSpan.FromSeconds(5));
            await AgentFrameCodec.WriteAsync(stream, response, writeBudget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
    }

    public async Task<AgentReply> DispatchAsync(AgentRequest request, CancellationToken ct)
    {
        switch (request.Command)
        {
            case "status":
                return StatusReply();
            case "settings":
                await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return new(true)
                    {
                        Settings = _platform.Credentials.Settings,
                        SettingsVersion = _settingsVersion,
                        Status = Status()
                    };
                }
                finally
                {
                    _settingsGate.Release();
                }
            case "save-settings":
                await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (request.SettingsVersion != _settingsVersion)
                        return new(false, "设置已在另一入口修改，请重新加载。");
                    var settings = request.Settings ?? throw new InvalidOperationException("设置为空");
                    var previous = _platform.Credentials.Settings;
                    await _platform.Credentials.SaveSettingsAsync(settings, ct).ConfigureAwait(false);
                    if (settings.AutoStart != previous.AutoStart)
                    {
                        var (applied, autoStartError) = await _platform.TryApplyAutoStartAsync(settings.AutoStart, ct).ConfigureAwait(false);
                        if (!applied)
                        {
                            await _platform.Credentials.SaveSettingsAsync(previous, ct).ConfigureAwait(false);
                            return new(false, autoStartError);
                        }
                    }
                    _settingsVersion = Guid.NewGuid();
                    await _platform.Credentials.LoadMissingPasswordsAsync(ct).ConfigureAwait(false);
                    _engine.OnSettingsSaved();
                    return new(true)
                    {
                        Settings = _platform.Credentials.Settings,
                        SettingsVersion = _settingsVersion,
                        Status = Status()
                    };
                }
                finally
                {
                    _settingsGate.Release();
                }
            case "unlock":
                await _platform.Credentials.LoadMissingPasswordsAsync(ct).ConfigureAwait(false);
                _engine.Coordinator.RequestImmediateCheck();
                return StatusReply();
            case "password":
                bool saved = await _platform.Credentials
                    .SetPasswordAsync(request.RuleId ?? "default", request.Password ?? "", request.Save, ct)
                    .ConfigureAwait(false);
                _engine.Coordinator.RequestImmediateCheck();
                return StatusReply(true, saved ? "" : _platform.PasswordSaveFallbackMessage);
            case "login":
                await _engine.Coordinator.ManualConnectAsync().ConfigureAwait(false);
                return StatusReply(_engine.Coordinator.LastResult?.Success == true, _engine.Coordinator.LastResult?.Message ?? "");
            case "captcha":
                var image = _engine.Coordinator.HasPendingCaptcha ? _engine.Coordinator.PendingCaptcha : null;
                return new(image is not null, image is null ? "当前没有验证码" : "")
                { Captcha = image?.Bytes, Status = Status() };
            case "captcha-refresh":
                await _engine.Coordinator.RefreshCaptchaAsync().ConfigureAwait(false);
                var refreshed = _engine.Coordinator.HasPendingCaptcha ? _engine.Coordinator.PendingCaptcha : null;
                return new(refreshed is not null, refreshed is null ? "无法刷新验证码" : "")
                { Captcha = refreshed?.Bytes, Status = Status() };
            case "captcha-submit":
                var result = await _engine.Coordinator.SubmitCaptchaAsync(request.Code ?? "").ConfigureAwait(false);
                return StatusReply(result.Success, result.Message);
            case "devices":
                int? port = await _engine.Ports.DiscoverAsync(ct).ConfigureAwait(false);
                await _engine.Devices.RefreshAsync(port ?? _engine.Profiles.Resolve().Port, ct).ConfigureAwait(false);
                return DevicesReply();
            case "device-offline":
                OnlineDevice? device;
                lock (_deviceTokensGate)
                {
                    _deviceTokens.TryGetValue(request.Device ?? "", out device);
                }
                if (device is null || !device.CanForceOffline || device.IsCurrent)
                    return new(false, "设备列表已过期或该设备为本机，请先刷新列表。");
                bool removed = await _engine.Devices.TakeOfflineAsync(device, ct).ConfigureAwait(false);
                return DevicesReply(removed);
            case "disconnect":
                if (_engine.Devices.State != DeviceListState.Ready)
                {
                    int? disconnectPort = await _engine.Ports.DiscoverAsync(ct).ConfigureAwait(false);
                    await _engine.Devices.RefreshAsync(disconnectPort ?? _engine.Profiles.Resolve().Port, ct).ConfigureAwait(false);
                }
                bool disconnected = await _engine.Devices.DisconnectSelfAsync(ct).ConfigureAwait(false);
                if (disconnected)
                {
                    lock (_deviceTokensGate) _deviceTokens.Clear();
                    _engine.Coordinator.RequestImmediateCheck();
                    return new(true, "已断开本机") { Devices = Array.Empty<DeviceView>(), Status = Status() };
                }
                return DevicesReply(false);
            case "probe":
                var probe = await _engine.Guard.ProbeNowAsync().ConfigureAwait(false);
                return new(probe.Success, probe.Detail) { Probe = probe, Status = Status() };
            case "guard-reconnect":
                if (_engine.Failover.IsBusy)
                    return new(false, "正在执行断网自动换 Wi-Fi，请稍后再试。");
                if (!_engine.CanGuardReauthenticate())
                    return new(false, "请先设置当前账号密码，并完成待处理的验证码。");
                bool reconnected = await _engine.Guard.DisposeNowAsync().ConfigureAwait(false);
                return StatusReply(reconnected);
            default:
                return new(false, "未知命令");
        }
    }

    private AgentStatus Status()
    {
        var profile = _engine.Profiles.Resolve();
        return new(
            _engine.Coordinator.State,
            _engine.Coordinator.LastResult?.Message ?? "",
            profile.Rule?.Ssid is { Length: > 0 } ssid
                ? ssid
                : profile.Rule?.MatchType.ToString() ?? "默认账号",
            _platform.Network.GetCurrent(),
            _engine.NetworkEpoch,
            profile.Port,
            _engine.Guard.Status,
            _engine.Coordinator.HasPendingCaptcha,
            profile.Password.Length != 0,
            !_credentialsLoaded
                ? "正在读取配置"
                : profile.Password.Length == 0
                    ? _platform.MissingPasswordStatusText
                    : "密码可用",
            _engine.Failover.Status,
            _engine.Coordinator.PortalHealth,
            _engine.Coordinator.ExternalHealth,
            _engine.Coordinator.UnattendedHealthText,
            _engine.Journal.Snapshot());
    }

    private AgentReply StatusReply(bool success = true, string message = "") =>
        new(success, message) { Status = Status() };

    private AgentReply DevicesReply(bool operationSucceeded = true)
    {
        DeviceView[] devices;
        lock (_deviceTokensGate)
        {
            _deviceTokens.Clear();
            devices = _engine.Devices.Devices.Select(device =>
            {
                string token = Guid.NewGuid().ToString("N");
                _deviceTokens.Add(token, device);
                return new DeviceView(token, device.DisplayName, device.Ip, device.Mac, device.LoginTime,
                    device.IsCurrent, device.CanForceOffline, device.Status);
            }).ToArray();
        }
        bool ok = _engine.Devices.State == DeviceListState.Ready && operationSucceeded;
        string error = ok ? "" : string.IsNullOrEmpty(_engine.Devices.Error) ? "操作失败，请刷新设备列表。" : _engine.Devices.Error;
        return new(ok, error) { Devices = devices, Status = Status() };
    }

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync().ConfigureAwait(false);
        _settingsGate.Dispose();
        _connectionSlots.Dispose();
    }
}
