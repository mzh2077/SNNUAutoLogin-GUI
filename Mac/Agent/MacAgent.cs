using System.Net.Sockets;
using System.Text.Json;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// macOS 后台代理。核心状态机全部来自 Shared 项目，这里只做平台宿主：
/// Unix 域套接字、Application Support 路径、钥匙串、networksetup 和 launchd。
/// 协议与 Linux 端相同，界面可以按同一套命令接入。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
internal sealed class MacAgent : IAsyncDisposable
{
    private readonly MacCredentials _credentials = new();
    private readonly MacNetworkAccess _network = new();
    private readonly PortalClient _portal;
    private readonly NetworkProbeService _probe = new();
    private readonly PortalPortDiscovery _ports;
    private readonly ConnectionProfileResolver _profiles;
    private readonly LoginCoordinator _login;
    private readonly DeviceManager _devices;
    private readonly DeviceGuardService _guard;
    private readonly Dictionary<string, OnlineDevice> _deviceTokens = new(StringComparer.Ordinal);
    private readonly object _deviceTokensGate = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _connectionSlots = new(16, 16);
    private bool _credentialsLoaded;
    private readonly bool _autoStart;
    private Guid _settingsVersion = Guid.NewGuid();
    private int _networkVersion;

    public MacAgent(bool autoStart, PortalClient? portal = null)
    {
        _autoStart = autoStart;
        _portal = portal ?? new PortalClient();
        _ports = new(_portal);
        _profiles = new(_credentials, _network, _ports, allowDefaultRulePassword: false);
        _login = new(_credentials, EventDispatcher.Inline, _profiles, _ports, autoStart, _portal);
        _devices = new(EventDispatcher.Inline, _portal, ownsClient: false);
        _guard = new(_credentials, _portal, _probe, () => _profiles.Resolve().Port,
            RequestGuardReauthentication, _ => { }, CanGuardReauthenticate, _login.TryDisconnectForGuardAsync);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string directory = MacPaths.AppDirectory;
        Directory.CreateDirectory(directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
            || (File.GetUnixFileMode(directory) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite
                | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("运行目录必须由当前用户独占");

        using var instance = new FileStream(Path.Combine(directory, "agent.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        string path = MacPaths.SocketPath;
        File.Delete(path);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(12);
            await _credentials.LoadAsync(ct);
            await _network.InitializeAsync(ct);
            _credentialsLoaded = true;
            _login.SetStartupLogin(_autoStart && _credentials.Settings.AutoStart);
            _login.Start();
            _guard.Start();
            using var watcherStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = _network.WatchAsync(NetworkChanged, watcherStop.Token);
            var activeConnections = new List<Task>();
            var connectionsGate = new object();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _connectionSlots.WaitAsync(ct);
                    Socket connection;
                    try
                    {
                        connection = await listener.AcceptAsync(ct);
                    }
                    catch (SocketException)
                    {
                        _connectionSlots.Release();
                        await Task.Delay(50, ct);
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
                                await ServeAsync(connection, ct);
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
                await watcherStop.CancelAsync();
                Task[] pending;
                lock (connectionsGate) pending = [.. activeConnections];
                try { await Task.WhenAll(pending); } catch { }
                await watcher;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { File.Delete(path); }
    }

    private void NetworkChanged()
    {
        Interlocked.Increment(ref _networkVersion);
        _ports.Invalidate();
        _profiles.SetDiscoveredPort(0);
        _devices.Invalidate();
        _login.InvalidateNetwork();
        _guard.NotifyNetworkChanged();
    }

    private bool CanGuardReauthenticate()
    {
        var profile = _profiles.Resolve();
        return !_login.HasPendingCaptcha && profile.Account.Length != 0 && profile.Password.Length != 0;
    }

    private void RequestGuardReauthentication()
    {
        _devices.Invalidate();
        Interlocked.Increment(ref _networkVersion);
        _login.RequestReauthenticate();
    }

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
                    request = await AgentClient.ReadAsync<AgentRequest>(stream, readBudget.Token);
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
                response = await DispatchAsync(request, requestBudget.Token);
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
            Console.Error.WriteLine($"[MacAgent] 处理请求异常：{ex}");
            response = new(false, "后台处理请求失败");
        }
        try
        {
            using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeBudget.CancelAfter(TimeSpan.FromSeconds(5));
            await AgentClient.WriteAsync(stream, response, writeBudget.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
    }

    private async Task<AgentReply> DispatchAsync(AgentRequest request, CancellationToken ct)
    {
        switch (request.Command)
        {
            case "status":
                return StatusReply();
            case "settings":
                await _settingsGate.WaitAsync(ct);
                try
                {
                    return new(true) { Settings = _credentials.Settings, SettingsVersion = _settingsVersion, Status = Status() };
                }
                finally
                {
                    _settingsGate.Release();
                }
            case "save-settings":
                await _settingsGate.WaitAsync(ct);
                try
                {
                    if (request.SettingsVersion != _settingsVersion)
                        return new(false, "设置已在另一入口修改，请重新加载。");
                    var settings = request.Settings ?? throw new InvalidOperationException("设置为空");
                    var previous = _credentials.Settings;
                    await _credentials.SaveSettingsAsync(settings, ct);
                    if (settings.AutoStart != previous.AutoStart
                        && !await LaunchAgentService.SetEnabledAsync(settings.AutoStart, ct))
                    {
                        await _credentials.SaveSettingsAsync(previous, ct);
                        return new(false, "无法更新登录项。请确认后台程序已移出下载目录并位于可执行路径。");
                    }
                    _settingsVersion = Guid.NewGuid();
                    await _credentials.LoadMissingPasswordsAsync(ct);
                    _login.InvalidateNetwork();
                    _ = _guard.EvaluateAsync();
                    return new(true) { Settings = _credentials.Settings, SettingsVersion = _settingsVersion, Status = Status() };
                }
                finally
                {
                    _settingsGate.Release();
                }
            case "unlock":
                await _credentials.LoadMissingPasswordsAsync(ct);
                _login.RequestImmediateCheck();
                return StatusReply();
            case "password":
                bool saved = await _credentials.SetPasswordAsync(request.RuleId ?? "default", request.Password ?? "", request.Save, ct);
                _login.RequestImmediateCheck();
                return StatusReply(true, saved ? "" : "钥匙串不可写，密码仅保留在当前后台进程。");
            case "login":
                await _login.ManualConnectAsync();
                return StatusReply(_login.LastResult?.Success == true, _login.LastResult?.Message ?? "");
            case "captcha":
                var image = _login.HasPendingCaptcha ? _login.PendingCaptcha : null;
                return new(image is not null, image is null ? "当前没有验证码" : "")
                { Captcha = image?.Bytes, Status = Status() };
            case "captcha-refresh":
                await _login.RefreshCaptchaAsync();
                var refreshed = _login.HasPendingCaptcha ? _login.PendingCaptcha : null;
                return new(refreshed is not null, refreshed is null ? "无法刷新验证码" : "")
                { Captcha = refreshed?.Bytes, Status = Status() };
            case "captcha-submit":
                var result = await _login.SubmitCaptchaAsync(request.Code ?? "");
                return StatusReply(result.Success, result.Message);
            case "devices":
                int? port = await _ports.DiscoverAsync(ct);
                await _devices.RefreshAsync(port ?? _profiles.Resolve().Port, ct);
                return DevicesReply();
            case "device-offline":
                OnlineDevice? device;
                lock (_deviceTokensGate)
                {
                    _deviceTokens.TryGetValue(request.Device ?? "", out device);
                }
                if (device is null || !device.CanForceOffline || device.IsCurrent)
                    return new(false, "设备列表已过期或该设备为本机，请先刷新列表。");
                bool removed = await _devices.TakeOfflineAsync(device, ct);
                return DevicesReply(removed);
            case "disconnect":
                if (_devices.State != DeviceListState.Ready)
                {
                    int? disconnectPort = await _ports.DiscoverAsync(ct);
                    await _devices.RefreshAsync(disconnectPort ?? _profiles.Resolve().Port, ct);
                }
                bool disconnected = await _devices.DisconnectSelfAsync(ct);
                if (disconnected)
                {
                    lock (_deviceTokensGate) _deviceTokens.Clear();
                    _login.RequestImmediateCheck();
                    return new(true, "已断开本机") { Devices = Array.Empty<DeviceView>(), Status = Status() };
                }
                return DevicesReply(false);
            case "probe":
                var probe = await _guard.ProbeNowAsync();
                return new(probe.Success, probe.Detail) { Probe = probe, Status = Status() };
            case "guard-reconnect":
                if (!CanGuardReauthenticate())
                    return new(false, "请先设置当前账号密码，并完成待处理的验证码。");
                bool reconnected = await _guard.DisposeNowAsync();
                return StatusReply(reconnected);
            default:
                return new(false, "未知命令");
        }
    }

    private AgentStatus Status()
    {
        var profile = _profiles.Resolve();
        return new(_login.State, _login.LastResult?.Message ?? "",
            profile.Rule?.Ssid is { Length: > 0 } ssid
                ? ssid
                : profile.Rule?.MatchType.ToString() ?? "默认账号",
            _network.GetCurrent(), Volatile.Read(ref _networkVersion), profile.Port, _guard.Status,
            _login.HasPendingCaptcha, profile.Password.Length != 0,
            !_credentialsLoaded
                ? "正在读取配置"
                : profile.Password.Length == 0
                    ? "未配置密码，或钥匙串不可用／尚未解锁"
                    : "密码可用");
    }

    private AgentReply StatusReply(bool success = true, string message = "") =>
        new(success, message) { Status = Status() };

    private AgentReply DevicesReply(bool operationSucceeded = true)
    {
        DeviceView[] devices;
        lock (_deviceTokensGate)
        {
            _deviceTokens.Clear();
            devices = _devices.Devices.Select(device =>
            {
                string token = Guid.NewGuid().ToString("N");
                _deviceTokens.Add(token, device);
                return new DeviceView(token, device.DisplayName, device.Ip, device.Mac, device.LoginTime,
                    device.IsCurrent, device.CanForceOffline, device.Status);
            }).ToArray();
        }
        bool ok = _devices.State == DeviceListState.Ready && operationSucceeded;
        string error = ok ? "" : string.IsNullOrEmpty(_devices.Error) ? "操作失败，请刷新设备列表。" : _devices.Error;
        return new(ok, error) { Devices = devices, Status = Status() };
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_guard.DisposeAsync().AsTask(), _login.DisposeAsync().AsTask(), _devices.DisposeAsync().AsTask());
        _ports.Dispose();
        _probe.Dispose();
        _portal.Dispose();
        _settingsGate.Dispose();
        _connectionSlots.Dispose();
    }
}
