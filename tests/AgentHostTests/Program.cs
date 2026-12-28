using System.Net;
using System.Text;
using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Services;
using Xunit;

namespace AgentHostTests;

public sealed class AgentHostSuiteTests
{
    [Fact]
    public async Task AgentHost_ContractConflictAndTimeChecks_Pass()
    {
        int passed = 0;
        void Check(bool condition, string name)
        {
            Assert.True(condition, "FAILED: " + name);
            passed++;
            Console.WriteLine("PASS " + name);
        }

// ────────────────────────── 1. AgentHost 协议契约测试（全部 15 条命令） ──────────────────────────
{
    var platform = new FakePlatformAgent();
    var fixture = new MockPortalFixture();
    await using var server = new AgentHostServer(platform, autoStart: false, portal: new PortalClient(fixture.Transport));

    // status
    var status = await server.DispatchAsync(new AgentRequest("status"), CancellationToken.None);
    Check(status.Success && status.Status is not null, "contract: status returns AgentStatus");

    // settings
    var settingsReply = await server.DispatchAsync(new AgentRequest("settings"), CancellationToken.None);
    Check(settingsReply.Success && settingsReply.Settings is not null && settingsReply.SettingsVersion != Guid.Empty,
        "contract: settings returns Settings and SettingsVersion");

    // save-settings: stale version rejected
    var staleReply = await server.DispatchAsync(
        new AgentRequest("save-settings") { Settings = new AppSettings { Account = "stale" }, SettingsVersion = Guid.NewGuid() },
        CancellationToken.None);
    Check(!staleReply.Success && staleReply.Message.Contains("修改"), "contract: save-settings rejects stale SettingsVersion");

    // save-settings: auto-start failure rolls back settings
    platform.AutoStartResult = (false, "登录项写入失败");
    var rollbackSettings = new AppSettings { Account = "rollback-user", AutoStart = true };
    var rollbackReply = await server.DispatchAsync(
        new AgentRequest("save-settings") { Settings = rollbackSettings, SettingsVersion = settingsReply.SettingsVersion },
        CancellationToken.None);
    Check(!rollbackReply.Success && rollbackReply.Message == "登录项写入失败" && platform.Credentials.Settings.Account == "",
        "contract: save-settings rolls back on auto-start failure");

    // save-settings: success returns updated Settings and fresh SettingsVersion
    platform.AutoStartResult = (true, "");
    var updated = new AppSettings { Account = "20201234", Operator = Operator.Campus, AutoStart = true, DeviceGuardEnabled = true };
    var savedReply = await server.DispatchAsync(
        new AgentRequest("save-settings") { Settings = updated, SettingsVersion = settingsReply.SettingsVersion },
        CancellationToken.None);
    Check(savedReply.Success
        && savedReply.Settings?.Account == "20201234"
        && savedReply.SettingsVersion != Guid.Empty
        && savedReply.SettingsVersion != settingsReply.SettingsVersion,
        "contract: save-settings returns updated Settings and new SettingsVersion");

    // unlock
    var unlockReply = await server.DispatchAsync(new AgentRequest("unlock"), CancellationToken.None);
    Check(unlockReply.Success && unlockReply.Status is not null, "contract: unlock succeeds");

    // password (fallback message when keyring unwritable)
    platform.FakeCredentials.KeyringWritable = false;
    var pwdFallback = await server.DispatchAsync(
        new AgentRequest("password") { RuleId = "default", Password = "secret", Save = true },
        CancellationToken.None);
    Check(pwdFallback.Success
        && pwdFallback.Message == platform.PasswordSaveFallbackMessage
        && pwdFallback.Status?.CanAuthenticate == true,
        "contract: password returns fallback message when keyring is unwritable");

    // login -> triggers captcha
    var loginReply = await server.DispatchAsync(new AgentRequest("login"), CancellationToken.None);
    Check(!loginReply.Success && loginReply.Status?.AwaitingCaptcha == true,
        "contract: login enters captcha state when portal demands captcha");

    // captcha
    var captchaReply = await server.DispatchAsync(new AgentRequest("captcha"), CancellationToken.None);
    Check(captchaReply.Success && captchaReply.Captcha?.SequenceEqual(MockPortalFixture.CaptchaBytes) == true,
        "contract: captcha returns pending image bytes");

    // captcha-refresh
    var refreshReply = await server.DispatchAsync(new AgentRequest("captcha-refresh"), CancellationToken.None);
    Check(refreshReply.Success && refreshReply.Captcha?.SequenceEqual(MockPortalFixture.CaptchaBytes) == true,
        "contract: captcha-refresh returns refreshed image bytes");

    // captcha-submit
    var submitReply = await server.DispatchAsync(new AgentRequest("captcha-submit") { Code = "1234" }, CancellationToken.None);
    Check(submitReply.Success && submitReply.Status?.State == ConnState.Online && submitReply.Status?.AwaitingCaptcha == false,
        "contract: captcha-submit completes login");

    // devices
    var devicesReply = await server.DispatchAsync(new AgentRequest("devices"), CancellationToken.None);
    Check(devicesReply.Success && devicesReply.Devices?.Length == 2,
        "contract: devices returns parsed device list");

    var selfDevice = devicesReply.Devices!.First(d => d.IsCurrent);
    var otherDevice = devicesReply.Devices!.First(d => !d.IsCurrent);

    // device-offline: self device blocked
    var selfOfflineReply = await server.DispatchAsync(
        new AgentRequest("device-offline") { Device = selfDevice.Id }, CancellationToken.None);
    Check(!selfOfflineReply.Success, "contract: device-offline rejects current device");

    // device-offline: stale token blocked
    var staleTokenReply = await server.DispatchAsync(
        new AgentRequest("device-offline") { Device = "unknown-token" }, CancellationToken.None);
    Check(!staleTokenReply.Success, "contract: device-offline rejects unknown token");

    // device-offline: remote device succeeds
    var otherOfflineReply = await server.DispatchAsync(
        new AgentRequest("device-offline") { Device = otherDevice.Id }, CancellationToken.None);
    Check(otherOfflineReply.Success && fixture.ForceOfflines == 1,
        "contract: device-offline forces remote device offline");

    // probe
    var probeReply = await server.DispatchAsync(new AgentRequest("probe"), CancellationToken.None);
    Check(probeReply.Probe is not null && probeReply.Status is not null, "contract: probe returns ProbeResult");

    // disconnect (while online)
    var disconnectReply = await server.DispatchAsync(new AgentRequest("disconnect"), CancellationToken.None);
    Check(disconnectReply.Success && disconnectReply.Devices?.Length == 0, "contract: disconnect logs off self");

    // guard-reconnect
    var guardReconnect = await server.DispatchAsync(new AgentRequest("guard-reconnect"), CancellationToken.None);
    Check(guardReconnect.Success && fixture.Disconnects >= 2, "contract: guard-reconnect disposes via coordinator");

    // unknown command
    var unknownReply = await server.DispatchAsync(new AgentRequest("no-such-command"), CancellationToken.None);
    Check(!unknownReply.Success && unknownReply.Message == "未知命令", "contract: unknown command rejected");
}

// ────────────────────────── 2. 并发冲突回归测试（AutoLoginEngine） ──────────────────────────
{
    // 2a. 等验证码期间守卫触发处置：不得踢掉本机会话
    var creds = new FakeAgentCredentials();
    creds.Settings.Account = "20201234";
    creds.Settings.DeviceGuardEnabled = true;
    await creds.SetPasswordAsync("default", "secret", save: false, CancellationToken.None);

    var net = new FakeAgentNetworkAccess();
    var fixture = new MockPortalFixture();
    await using var engine = new AutoLoginEngine(
        creds, net, EventDispatcher.Inline, allowDefaultRulePassword: false, launchedAtStartup: false,
        portal: new PortalClient(fixture.Transport));

    await engine.Coordinator.ManualConnectAsync();
    Check(engine.Coordinator.HasPendingCaptcha, "conflict: coordinator enters captcha state");
    Check(!engine.CanGuardReauthenticate(), "conflict: guard refuses to evaluate while awaiting captcha");

    bool disposedDuringCaptcha = await engine.Guard.DisposeNowAsync();
    Check(!disposedDuringCaptcha && fixture.Disconnects == 0,
        "conflict: guard DisposeNowAsync skips disconnect while awaiting captcha");
    Check(engine.Guard.Status.State != DeviceGuardState.Stopped && engine.Guard.Status.State != DeviceGuardState.Cooldown,
        "conflict: skipped guard disconnect does not count as failure or enter cooldown");

    // 2b. 网络切换统一推进 NetworkEpoch 并作废挂起的验证码
    int epochBefore = engine.NetworkEpoch;
    engine.NotifyNetworkChanged();
    Check(engine.NetworkEpoch == epochBefore + 1 && !engine.Coordinator.HasPendingCaptcha,
        "conflict: NotifyNetworkChanged advances NetworkEpoch and invalidates pending captcha");
}

{
    // 2c. 手动登录持有协调器锁期间，守卫触发处置必须串行等待，不得并发撞车
    var creds = new FakeAgentCredentials();
    creds.Settings.Account = "20201234";
    creds.Settings.DeviceGuardEnabled = true;
    await creds.SetPasswordAsync("default", "secret", save: false, CancellationToken.None);

    var loginEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fixture = new MockPortalFixture
    {
        RequireCaptcha = false,
        OnLoginPost = async () =>
        {
            loginEntered.TrySetResult();
            await releaseLogin.Task;
        }
    };

    await using var engine = new AutoLoginEngine(
        creds, new FakeAgentNetworkAccess(), EventDispatcher.Inline, allowDefaultRulePassword: false,
        portal: new PortalClient(fixture.Transport));

    var loginTask = engine.Coordinator.ManualConnectAsync();
    await loginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var guardTask = engine.Guard.DisposeNowAsync();
    await Task.Delay(80);
    Check(fixture.Disconnects == 0, "conflict: guard waits for coordinator lock instead of disconnecting mid-login");

    releaseLogin.TrySetResult();
    await Task.WhenAll(loginTask, guardTask).WaitAsync(TimeSpan.FromSeconds(5));
    Check(fixture.Disconnects == 1, "conflict: guard disconnects cleanly after manual login finishes");
}

// ────────────────────────── 3. TimeProvider 确定性时间测试 ──────────────────────────
{
    var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.FromHours(8)));
    var creds = new FakeAgentCredentials();
    creds.Settings.Account = "20201234";
    creds.Settings.AutoReconnect = true;
    creds.Settings.ReauthenticateIntervalHours = 2;
    creds.Settings.DeviceGuardEnabled = true;
    await creds.SetPasswordAsync("default", "secret", save: false, CancellationToken.None);

    var fixture = new MockPortalFixture { RequireCaptcha = false };
    await using var engine = new AutoLoginEngine(
        creds, new FakeAgentNetworkAccess(), EventDispatcher.Inline,
        allowDefaultRulePassword: false, portal: new PortalClient(fixture.Transport), timeProvider: clock);

    // 首次登录建立在线状态
    await engine.Coordinator.ManualConnectAsync();
    Check(engine.Coordinator.State == ConnState.Online, "time: initial login succeeds");

    // 推进 1 小时 59 分：定时重认证尚未到期，不触发断开
    clock.Advance(TimeSpan.FromMinutes(119));
    await engine.Coordinator.RefreshAsync();
    Check(fixture.Disconnects == 0, "time: periodic reauth does not fire before interval");

    // 再推进 2 分钟（总计 2 小时 1 分）：定时重认证触发断开并重新认证
    clock.Advance(TimeSpan.FromMinutes(2));
    await engine.Coordinator.RefreshAsync();
    Check(fixture.Disconnects == 1 && engine.Coordinator.State == ConnState.Online,
        "time: periodic reauth fires deterministically when TimeProvider advances");

    // 守卫处置进入 600s 冷却：599s 时仍在冷却，推进到 601s 后立即解除冷却
    bool disposed = await engine.Guard.DisposeNowAsync();
    Check(disposed && engine.Guard.Status.State == DeviceGuardState.Cooldown,
        "time: guard enters 600s cooldown after disposal");

    clock.Advance(TimeSpan.FromSeconds(599));
    await engine.Guard.EvaluateAsync();
    Check(engine.Guard.Status.State == DeviceGuardState.Cooldown,
        "time: guard stays in cooldown at 599s");

    clock.Advance(TimeSpan.FromSeconds(2));
    await engine.Guard.EvaluateAsync();
    Check(engine.Guard.Status.State != DeviceGuardState.Cooldown,
        "time: guard exits cooldown deterministically after 601s");
}

Console.WriteLine($"All {passed} AgentHost contract, conflict & time checks passed.");
    }
}

// ────────────────────────── Test Doubles ──────────────────────────

sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
{
    private DateTimeOffset _now = startUtc;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}

sealed class FakePlatformAgent : IPlatformAgent
{
    public FakeAgentCredentials FakeCredentials { get; } = new();
    public FakeAgentNetworkAccess FakeNetwork { get; } = new();
    public (bool Success, string Error) AutoStartResult { get; set; } = (true, "");

    public string LogTag => "FakeAgent";
    public string RuntimeDirectory => Path.GetTempPath();
    public string SocketPath => Path.Combine(Path.GetTempPath(), "fake.sock");
    public IAgentCredentials Credentials => FakeCredentials;
    public IAgentNetworkAccess Network => FakeNetwork;
    public string PasswordSaveFallbackMessage => "密钥环不可写，密码仅保留在当前后台进程。";
    public string MissingPasswordStatusText => "未配置密码";
    public Task<(bool Success, string Error)> TryApplyAutoStartAsync(bool enabled, CancellationToken ct) =>
        Task.FromResult(AutoStartResult);
}

sealed class FakeAgentCredentials : IAgentCredentials
{
    private AppSettings _settings = new() { AutoStart = false, AutoReconnect = false };
    private readonly Dictionary<string, string> _passwords = new(StringComparer.Ordinal);

    public bool KeyringWritable { get; set; } = true;
    public AppSettings Settings => _settings;
    public string LoadPassword() => _passwords.TryGetValue("default", out var p) ? p : "";
    public bool HasPassword => LoadPassword().Length != 0;
    public string LoadRulePassword(string ruleId) => _passwords.TryGetValue(ruleId, out var p) ? p : "";
    public Task LoadAsync(CancellationToken ct) => Task.CompletedTask;
    public Task LoadMissingPasswordsAsync(CancellationToken ct) => Task.CompletedTask;
    public Task SaveSettingsAsync(AppSettings settings, CancellationToken ct)
    {
        _settings = settings;
        return Task.CompletedTask;
    }
    public Task<bool> SetPasswordAsync(string key, string password, bool save, CancellationToken ct)
    {
        _passwords[key] = password;
        return Task.FromResult(!save || KeyringWritable);
    }
}

sealed class FakeAgentNetworkAccess : IAgentNetworkAccess
{
    public NetworkAccessInfo GetCurrent() => new() { Kind = NetworkAccessKind.Wired, InterfaceDescription = "eth0" };
    public void Invalidate() { }
    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
    public Task WatchAsync(Action changed, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
}

sealed class MockPortalFixture
{
    public static readonly byte[] CaptchaBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jP3sAAAAASUVORK5CYII=");

    private bool _online;
    public bool RequireCaptcha { get; set; } = true;
    public int Disconnects { get; private set; }
    public int ForceOfflines { get; private set; }
    public Func<Task>? OnLoginPost { get; set; }

    public HttpMessageHandler Transport(int port) => new DelegateHandler(async (req, ct) =>
    {
        string path = req.RequestUri!.AbsolutePath;
        string query = req.RequestUri.Query;

        if (path == "/")
            return Html("<script>window.location='http://202.117.144.205:8603/snnuportal/login.jsp'</script>");

        if (path.EndsWith("/logoff", StringComparison.Ordinal))
        {
            Disconnects++;
            _online = false;
            return Html("<html><body>已断开</body></html>");
        }

        if (path.EndsWith("/checkcode.jsp", StringComparison.Ordinal))
        {
            var img = new ByteArrayContent(CaptchaBytes);
            img.Headers.ContentType = new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = img };
        }

        if (path.EndsWith("/devices.jsp", StringComparison.Ordinal))
        {
            if (query.Contains("type=dm", StringComparison.Ordinal))
            {
                ForceOfflines++;
                return Html("<html><body>OK</body></html>");
            }
            return Html("""
                <html><body><table><tbody id="ec_table_body">
                <tr><td>10.1.2.3</td><td>AA:BB:CC:DD:EE:01</td><td>2026-12-26 10:00:00</td><td>本机PC</td><td>长安校区</td><td><a href="#" onclick="dm('s1')">下线</a></td></tr>
                <tr><td>10.1.2.4</td><td>AA:BB:CC:DD:EE:02</td><td>2026-12-26 10:05:00</td><td>Phone</td><td>长安校区</td><td><a href="#" onclick="dm('s2')">下线</a></td></tr>
                </tbody></table></body></html>
                """);
        }

        if (path.EndsWith("/userstatus.jsp", StringComparison.Ordinal))
        {
            if (!_online) return Html("<html><body>未认证</body></html>");
            return Html("""
                <html><body>
                当前登录账号：20201234 当前IP：10.1.2.3 上线时间：2026-12-26 10:00:00
                <iframe src="devices.jsp?vloginid=1&ts=2&id=3"></iframe>
                </body></html>
                """);
        }

        if (req.Method == HttpMethod.Get)
        {
            if (_online)
                return Html("<html><body>当前登录账号：20201234 当前IP：10.1.2.3 上线时间：2026-12-26 10:00:00</body></html>");
            string captchaHtml = RequireCaptcha
                ? "<input type=\"text\" name=\"checkcode\" /><img src=\"/snnuportal/checkcode.jsp\" />"
                : "";
            return Html($"<html><body><form action=\"/snnuportal/login\" method=\"post\"><input type=\"text\" name=\"account\" /><input type=\"password\" name=\"password\" />{captchaHtml}</form></body></html>");
        }

        if (req.Method == HttpMethod.Post && path.EndsWith("/login", StringComparison.Ordinal))
        {
            if (OnLoginPost is not null) await OnLoginPost();
            string body = await req.Content!.ReadAsStringAsync(ct);
            if (RequireCaptcha && !body.Contains("checkcode=1234", StringComparison.Ordinal))
                return Html("<html><body>验证码不正确</body></html>");

            _online = true;
            return Html("<html><body>当前登录账号：20201234 当前IP：10.1.2.3 上线时间：2026-12-26 10:00:00</body></html>");
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
