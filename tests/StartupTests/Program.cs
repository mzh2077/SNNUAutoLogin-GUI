using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using SNNUAutoLogin.Services;
using Xunit;

namespace StartupTests;

public sealed class StartupSuiteTests
{
    [Fact]
    public async Task Startup_RegistrationAndLoginRegression_Pass()
    {
        int checks = 0;
        void Check(bool condition, string name)
        {
            Assert.True(condition, name);
            Console.WriteLine("PASS " + name);
            checks++;
        }

const string releases = """
    [
      {"tag_name":"v1.6.3","draft":false,"prerelease":false},
      {"tag_name":"1.7.0","draft":false,"prerelease":false},
      {"tag_name":"1.6.2-fix","draft":false,"prerelease":false},
      {"tag_name":"linux-2.0.0","draft":false,"prerelease":false},
      {"tag_name":"2.0.0","draft":false,"prerelease":true},
      {"tag_name":"3.0.0","draft":true,"prerelease":false}
    ]
    """;
Check(ReleaseUpdateCheck.FindNewerTag(releases, new Version(1, 6, 2, 0)) == "1.7.0",
    "update check picks highest stable application version");
Check(ReleaseUpdateCheck.FindNewerTag(releases, new Version(1, 7, 0, 0)) is null,
    "update check skips current, draft, preview and platform-specific releases");
Check(ReleaseUpdateCheck.FindNewerTag(releases, new Version(1, 7, 0)) is null,
    "update check normalizes 3-part installed version");

string path = @"C:\Portable App\SNNUAutoLogin.exe";
void CheckRegistration(Func<bool, string, bool> setEnabled, Func<string, bool> isEnabled,
    Func<string?> readEntry, Action<string> writeLegacyEntry)
{
    Check(setEnabled(false, path), "disable absent entry");
    Check(setEnabled(true, path), "register absent entry");
    Check(readEntry() == $"\"{path}\" --tray", "quoted path and tray argument");
    string moved = @"C:\Moved App\SNNUAutoLogin.exe";
    Check(!isEnabled(moved), "same filename at old path is invalid");
    Check(setEnabled(true, moved), "repair moved portable path");
    Check(!isEnabled(path), "old path no longer matches");
    writeLegacyEntry($"\"{moved}\"");
    Check(!isEnabled(moved), "missing tray argument is invalid");
    Check(setEnabled(true, moved), "repair legacy command");
    Check(!setEnabled(true, ""), "empty path rejected");
    Check(setEnabled(false, moved) && readEntry() is null, "disable removes entry");
}

string? entry = null;
CheckRegistration(
    (enabled, executable) => StartupManager.SetEnabled(enabled, executable, () => entry, value => entry = value),
    executable => StartupManager.IsEnabled(executable, () => entry),
    () => entry,
    value => entry = value);

Check(!StartupManager.SetEnabled(true, path, () => entry, _ => throw new UnauthorizedAccessException()),
    "registry write denial is reported");
Check(!StartupManager.SetEnabled(false, path, () => throw new UnauthorizedAccessException(), _ => { }),
    "registry read denial does not confirm removal");
Check(!StartupManager.SetEnabled(true, path, () => entry, _ => { }),
    "registration must be verified after writing");

if (string.Equals(Environment.GetEnvironmentVariable("SNNU_REGISTRY_INTEGRATION"), "1", StringComparison.Ordinal))
{
    // Use a unique test key and leave the user's Run key untouched.
    string runKey = @"Software\SNNUAutoLogin.Tests\" + Guid.NewGuid().ToString("N");
    Console.WriteLine("Windows registry integration");
    try
    {
        CheckRegistration(
            (enabled, executable) => StartupManager.SetEnabled(enabled, executable, runKey),
            executable => StartupManager.IsEnabled(executable, runKey),
            () =>
            {
                using var key = Registry.CurrentUser.OpenSubKey(runKey);
                return key?.GetValue("SNNUAutoLogin") as string;
            },
            value =>
            {
                using var key = Registry.CurrentUser.OpenSubKey(runKey, true);
                key!.SetValue("SNNUAutoLogin", value);
            });
    }
    finally
    {
        Registry.CurrentUser.DeleteSubKeyTree(runKey, false);
    }
}

async Task Scenario(string name, bool startup, Action<CredentialStore>? configure,
    LoginResult status, LoginResult login, params int[] expectedCalls)
{
    var store = new CredentialStore();
    configure?.Invoke(store);
    PortalClient.Status = status;
    PortalClient.Login = login;
    PortalClient.LoginCalls = 0;
    using var coordinator = new LoginCoordinator(store, new DispatcherQueue(), startup);
    foreach (int expected in expectedCalls)
    {
        await coordinator.RefreshAsync();
        Check(PortalClient.LoginCalls == expected, name + " tick " + checks);
    }
}

var offline = LoginResult.Fail("offline");
var ok = new LoginResult { Success = true };
using (var coordinator = new LoginCoordinator(new CredentialStore(), new DispatcherQueue(), true))
{
    PortalClient.LoginCalls = 0;
    PortalClient.Status = ok;
    Check(await coordinator.RefreshStatusAsync() is null && coordinator.State == ConnState.Online,
        "status refresh confirms online session");

    PortalClient.Status = LoginResult.Fail("Portal unreachable");
    Check(await coordinator.RefreshStatusAsync() is not null && coordinator.State == ConnState.Online,
        "failed status refresh preserves verified state");

    var reply = new TaskCompletionSource<LoginResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    PortalClient.StatusRequest = ct => reply.Task.WaitAsync(ct);
    var inFlight = coordinator.RefreshStatusAsync();
    Check(await coordinator.RefreshStatusAsync() is not null, "status refresh skips occupied coordinator");
    coordinator.InvalidateNetwork();
    reply.SetResult(LoginResult.Fail("未认证"));
    Check(await inFlight is null && coordinator.State == ConnState.Online,
        "status refresh discards the previous network response");

    PortalClient.StatusRequest = ct => new TaskCompletionSource<LoginResult>().Task.WaitAsync(ct);
    Check((await coordinator.RefreshStatusAsync())?.Contains("超时") == true
        && coordinator.State == ConnState.Online, "status refresh times out without clearing verified state");

    PortalClient.StatusRequest = null;
    PortalClient.Status = LoginResult.Fail("Portal unreachable");
    bool observedPortalDown = false;
    coordinator.StateChanged += (_, _) => observedPortalDown = coordinator.PortalDown;
    await coordinator.RefreshAsync();
    Check(observedPortalDown && coordinator.PortalDown, "PortalDown is set before StateChanged fires");
    PortalClient.Status = LoginResult.Fail("未认证");
    Check(await coordinator.RefreshStatusAsync() is null && coordinator.State == ConnState.Offline
        && !coordinator.PortalDown && PortalClient.LoginCalls == 0,
        "status refresh confirms offline without logging in and clears PortalDown");
}
await Scenario("startup logs in once with reconnect off", true, null, offline, ok, 1, 1);
await Scenario("manual launch respects reconnect off", false, null, offline, ok, 0);
await Scenario("disabled startup does not log in", true, s => s.Settings.AutoStart = false, offline, ok, 0);
await Scenario("reconnect remains active", true, s => s.Settings.AutoReconnect = true, offline, ok, 1, 2);
await Scenario("failed startup retries", true, null, offline, LoginResult.Fail("rejected"), 1, 2);
await Scenario("missing password", true, s => s.Password = "", offline, ok, 0);
await Scenario("missing account", true, s => s.Settings.Account = " ", offline, ok, 0);

var pendingStore = new CredentialStore();
using (var coordinator = new LoginCoordinator(pendingStore, new DispatcherQueue(), true))
{
    PortalClient.LoginCalls = 0;
    PortalClient.Status = LoginResult.Fail("Portal unreachable");
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 0, "wait for network without submitting credentials");
    PortalClient.Status = offline;
    PortalClient.Login = ok;
    coordinator.SuppressAuto(true);
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 0, "suppression applies to startup login");
    coordinator.SuppressAuto(false);
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "startup login survives network delay");
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "no reconnect after startup success");
}

using (var coordinator = new LoginCoordinator(new CredentialStore(), new DispatcherQueue(), true))
{
    PortalClient.LoginCalls = 0;
    PortalClient.Status = ok;
    await coordinator.RefreshAsync();
    PortalClient.Status = offline;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 0, "already online completes startup login");
}
var switchStore = new CredentialStore();
switchStore.Settings.Account = "test@mobile";
using (var coordinator = new LoginCoordinator(switchStore, new DispatcherQueue()))
    Check(coordinator.ActiveOperator == Operator.Mobile, "displayed active operator honors the account suffix");
using (var coordinator = new LoginCoordinator(switchStore, new DispatcherQueue()))
{
    PortalClient.LoginCalls = 0;
    PortalClient.Login = ok;
    PortalClient.DisconnectSucceeds = false;
    await coordinator.ManualConnectAsync(Operator.Telecom);
    Check(PortalClient.LoginCalls == 0, "failed disconnect does not attempt outlet login");
    PortalClient.DisconnectSucceeds = true;
    await coordinator.ManualConnectAsync(Operator.Telecom);
    Check(PortalClient.LastOperator == Operator.Telecom && PortalClient.LastAccount == "test" && PortalClient.LastForce,
        "explicit outlet overrides the account suffix and forces login");
    Check(coordinator.ActiveOperator == Operator.Telecom, "displayed active operator follows the temporary outlet override");
    await coordinator.ManualConnectAsync();
    Check(PortalClient.LastOperator == Operator.Telecom, "subsequent login keeps the temporary outlet");
    int previousDisconnects = PortalClient.DisconnectCalls;
    await coordinator.ManualConnectAsync(reconnect: true);
    Check(PortalClient.DisconnectCallsAtLogin == previousDisconnects + 1 && PortalClient.LastForce
        && PortalClient.LastOperator == Operator.Telecom, "reconnect disconnects before forcing login on the current outlet");
}
var ruleResolver = new OutletRuleResolver();
using (var coordinator = new LoginCoordinator(switchStore, new DispatcherQueue(), ruleResolver))
{
    PortalClient.DisconnectSucceeds = true;
    PortalClient.Login = ok;
    await coordinator.ManualConnectAsync(Operator.Unicom);
    Check(PortalClient.LastOperator == Operator.Unicom && PortalClient.LastAccount == "rule-user"
        && PortalClient.LastPort == 8605 && PortalClient.LastForce,
        "explicit outlet uses rule credentials and assigned port but overrides rule operator and suffix");
    await coordinator.ManualConnectAsync();
    Check(PortalClient.LastOperator == Operator.Unicom, "rule does not undo the temporary outlet on reconnect");
    coordinator.InvalidateNetwork();
    await coordinator.ManualConnectAsync();
    Check(PortalClient.LastOperator == Operator.Mobile && PortalClient.LastAccount == "rule-user@mobile",
        "network change expires the temporary outlet and restores the rule");
}

// Advance only the scheduler anchor; these checks never wait for wall-clock hours.
void MakePeriodicDue(LoginCoordinator coordinator)
{
    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    typeof(LoginCoordinator).GetField("_periodicAnchor", flags)!.SetValue(coordinator, DateTimeOffset.UtcNow.AddHours(-25));
}
var periodicStore = new CredentialStore();
periodicStore.Settings.ReauthenticateIntervalHours = 24;
using (var coordinator = new LoginCoordinator(periodicStore, new DispatcherQueue()))
{
    PortalClient.Status = ok;
    PortalClient.Login = ok;
    PortalClient.LoginCalls = 0;
    PortalClient.DisconnectCalls = 0;
    PortalClient.DisconnectSucceeds = true;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 0, "periodic login waits for its interval");
    MakePeriodicDue(coordinator);
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1 && PortalClient.DisconnectCallsAtLogin == 1 && PortalClient.LastForce,
        "periodic login disconnects before forced authentication even when reconnect is off");
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "successful periodic login starts a fresh interval");
    MakePeriodicDue(coordinator);
    coordinator.SuppressAuto(true);
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "periodic authentication respects suppression");
    coordinator.SuppressAuto(false);
    PortalClient.DisconnectSucceeds = false;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "failed periodic disconnect does not submit credentials");
    PortalClient.DisconnectSucceeds = true;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "failed periodic attempt does not create a forced login storm");
    MakePeriodicDue(coordinator);
    periodicStore.Settings.ReauthenticateIntervalHours = 48;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "changing the interval resets the countdown");
    MakePeriodicDue(coordinator);
    periodicStore.Settings.ReauthenticateIntervalHours = 0;
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1, "disabled periodic authentication never forces a login");
}
// 手动连接：登录过程中的意外异常 / 网络切换不能把状态永久留在 Connecting
using (var coordinator = new LoginCoordinator(new CredentialStore(), new DispatcherQueue()))
{
    PortalClient.LoginRequest = () => throw new InvalidOperationException("boom");
    bool leaked = false;
    try { await coordinator.ManualConnectAsync(); }
    catch (InvalidOperationException) { leaked = true; }
    finally { PortalClient.LoginRequest = null; }
    Check(!leaked && coordinator.State == ConnState.Failed,
        "manual connect reports unexpected login exception instead of staying Connecting");
}
using (var coordinator = new LoginCoordinator(new CredentialStore(), new DispatcherQueue()))
{
    PortalClient.LoginRequest = () => { coordinator.InvalidateNetwork(); return Task.FromResult(ok); };
    try { await coordinator.ManualConnectAsync(); }
    finally { PortalClient.LoginRequest = null; }
    Check(coordinator.State != ConnState.Connecting, "network switch during manual login clears Connecting state");
}

// 强制重登标志不能被「状态查询途中网络切换」悄悄吃掉
using (var coordinator = new LoginCoordinator(new CredentialStore(), new DispatcherQueue(), true))
{
    PortalClient.LoginCalls = 0;
    PortalClient.Login = ok;
    PortalClient.Status = offline;
    PortalClient.StatusRequest = _ => { coordinator.InvalidateNetwork(); return Task.FromResult(offline); };
    coordinator.RequestReauthenticate();
    await coordinator.RefreshAsync();
    PortalClient.StatusRequest = null;
    Check(PortalClient.LoginCalls == 0, "forced check skips login while the network is switching");
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 1 && PortalClient.LastForce,
        "forced relogin survives a network switch during the status check");
}

// 无人值守：外网健康与门户认证分别观测，并在恢复后重新验证。
var recoveryStore = new CredentialStore();
recoveryStore.Settings.AutoReconnect = true;
recoveryStore.Settings.UnattendedRecoveryEnabled = true;
var recoveryClock = new RecoveryClock();
var recoveryProbe = new RecoveryProbe();
bool recoveryBusy = true;
using (var coordinator = new LoginCoordinator(recoveryStore, new DispatcherQueue(), null, null,
    timeProvider: recoveryClock, externalProbe: recoveryProbe,
    beginRecovery: () => recoveryBusy ? null : new RecoveryTestLease()))
{
    PortalClient.Status = ok;
    PortalClient.Login = ok;
    PortalClient.LoginCalls = 0;
    PortalClient.DisconnectCalls = 0;
    await coordinator.ObserveExternalHealthAsync(CancellationToken.None);
    await coordinator.RefreshAsync();
    Check(coordinator.State == ConnState.Checking && coordinator.PortalHealth == PortalHealthState.Authenticated,
        "portal online alone does not mean external health verified");
    recoveryClock.Advance();
    await coordinator.ObserveExternalHealthAsync(CancellationToken.None);
    recoveryClock.Advance();
    await coordinator.ObserveExternalHealthAsync(CancellationToken.None);
    await coordinator.RefreshAsync();
    Check(coordinator.ExternalHealth.State == ExternalHealthState.Unreachable && PortalClient.DisconnectCalls == 0,
        "confirmed outage cannot disconnect when recovery lease is busy");

    recoveryBusy = false;
    await coordinator.RefreshAsync();
    Check(PortalClient.DisconnectCalls == 1 && PortalClient.LoginCalls == 1
        && coordinator.State == ConnState.Checking
        && coordinator.ExternalHealth.State == ExternalHealthState.Unknown,
        "confirmed false-online repairs once and invalidates stale observation");

    recoveryProbe.Healthy = true;
    await coordinator.ObserveExternalHealthAsync(CancellationToken.None);
    await coordinator.RefreshAsync();
    Check(coordinator.State == ConnState.Online && coordinator.ExternalHealth.State == ExternalHealthState.Reachable,
        "verified external connectivity completes recovery");

    PortalClient.Status = LoginResult.Fail("Portal 超时");
    await coordinator.RefreshAsync();
    Check(coordinator.State == ConnState.Online && coordinator.PortalHealth == PortalHealthState.Unreachable
        && PortalClient.DisconnectCalls == 1, "portal unavailable does not tear down working egress");

    PortalClient.Status = ok;
    await coordinator.ManualConnectAsync();
    Check(coordinator.ExternalHealth.State == ExternalHealthState.Unknown && coordinator.State == ConnState.Checking,
        "manual authentication requires fresh external verification");

    await coordinator.ObserveExternalHealthAsync(CancellationToken.None);
    await coordinator.RefreshAsync();
    Check(coordinator.State == ConnState.Online, "manual authentication is online after fresh verification");
}

// 维护暂停应覆盖自动重连、定时认证和过时的强制重认证请求，但允许人工恢复。
var pauseStore = new CredentialStore();
var pauseClock = new RecoveryClock();
pauseStore.Settings.AutoReconnect = true;
pauseStore.Settings.RecoveryPauseUntilUnixSeconds = pauseClock.GetUtcNow().AddSeconds(30).ToUnixTimeSeconds();
PortalClient.Status = offline;
PortalClient.Login = ok;
PortalClient.LoginCalls = 0;
using (var coordinator = new LoginCoordinator(pauseStore, new DispatcherQueue(), null, null, timeProvider: pauseClock))
{
    coordinator.RequestReauthenticate();
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 0 && coordinator.RecoveryPaused, "maintenance pause blocks auto and forced recovery");
    await coordinator.ManualConnectAsync();
    Check(PortalClient.LoginCalls == 1, "maintenance pause still allows explicit manual login");
    coordinator.CompleteRecoveryAuthentication();
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 2 && PortalClient.LastForce,
        "maintenance pause completes authentication after an already executed disconnect or switch");
    pauseClock.Advance();
    await coordinator.RefreshAsync();
    Check(PortalClient.LoginCalls == 3 && !coordinator.RecoveryPaused && !PortalClient.LastForce,
        "maintenance expiration restores normal auto reconnect without stale forced request");
}

Console.WriteLine($"{checks} checks passed.");
    }
}

sealed class OutletRuleResolver : IConnectionProfileResolver
{
    private readonly ConnectionRule _rule = new() { Id = "wired-rule" };
    public EffectiveProfile Resolve() => new()
    {
        Account = "rule-user@mobile", Password = "rule-password", Port = 8605,
        Operator = Operator.Mobile, Rule = _rule, IsDefault = false
    };
    public void SetDiscoveredPort(int port) { }
}


sealed class RecoveryClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance() => _now = _now.AddSeconds(30);
}

sealed class RecoveryProbe : INetworkProbe
{
    public bool Healthy { get; set; }
    public Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(new ProbeResult { Success = Healthy });
}

sealed class RecoveryTestLease : IDisposable
{
    public void Dispose() { }
}
