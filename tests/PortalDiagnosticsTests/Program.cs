using System.Net;
using SNNUAutoLogin.Services;
using Xunit;

namespace PortalDiagnosticsTests;

public sealed class PortalDiagnosticsSuiteTests
{
    [Fact]
    public async Task PortalDiagnostics_AllChecks_Pass()
    {
        int count = 0;
        void Check(bool ok, string name)
        {
            Assert.True(ok, name);
            count++;
            Console.WriteLine("PASS " + name);
        }

var lines = new List<string>();
using (var http = new HttpClient(new PortalRequestHandler(new Transport((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture") })), lines.Add)))
{
    using var request = new HttpRequestMessage(HttpMethod.Post,
        "http://202.117.144.205:8603/snnuportal/login?account=private-user&token=private-token");
    request.Content = new StringContent("password=private-password");
    request.Headers.Add("Cookie", "session=private-cookie");
    request.Headers.TryAddWithoutValidation("Authorization", "Bearer private-authorization");
    using var response = await http.SendAsync(request);
    Check(response.IsSuccessStatusCode, "diagnostics preserve the response");
}
string all = string.Join('\n', lines);
Check(all.Contains("HTTP -> POST http://202.117.144.205:8603/snnuportal/login")
    && all.Contains("HTTP <- 200") && all.Contains("ms content-type=text/plain"),
    "raw trace includes method, path, response status, duration and content type");
Check(!all.Contains("private-") && !all.Contains("password=") && !all.Contains("Cookie"),
    "query values, body, cookies and authorization are excluded");

lines.Clear();
using (var http = new HttpClient(new PortalRequestHandler(new Transport((_, _) =>
    throw new IOException("fixture transport failure")), lines.Add)))
{
    try { await http.GetAsync("http://202.117.144.205:8603/snnuportal/userstatus.jsp"); }
    catch (IOException) { }
}
all = string.Join('\n', lines);
Check(all.Contains("HTTP !!") && all.Contains("System.IO.IOException: fixture transport failure")
    && all.Contains(" at "), "transport failures retain exception type and stack trace");

using (var http = new HttpClient(new PortalRequestHandler(new Transport((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), _ => throw new InvalidOperationException("logger failure"))))
{
    using var response = await http.GetAsync("http://202.117.144.205:8603/snnuportal/login");
    Check(response.IsSuccessStatusCode, "a diagnostic observer cannot break authentication");
}

using (var client = new PortalClient(_ => new Transport((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("未认证") }))))
{
    lines.Clear();
    client.Diagnostics += lines.Add;
    await client.GetStatusAsync(8605);
    Check(lines.Any(line => line.Contains(":8605/snnuportal/userstatus.jsp")),
        "PortalClient emits the actual selected port to diagnostics");
}
var fixture = new SessionFixture();
using (var shared = new PortalClient(fixture.CreateTransport))
{
    await using (var login = new LoginCoordinator(new Credentials(), EventDispatcher.Inline, null, null, client: shared))
    {
        await login.ManualConnectAsync();
        Check(login.State == ConnState.Online, "fixture login establishes an authenticated session: " + login.LastResult?.Message);
        using var devices = new DeviceManager(EventDispatcher.Inline, shared, ownsClient: false);
        await devices.RefreshAsync(8603);
        Check(devices.State == DeviceListState.Ready && fixture.FrameRequests == 1,
            "device query reuses the login session and resolves a relative iframe");
        Check(fixture.LastFrameQuery == "?first=1&second=2", "HTML query separators are decoded");
        fixture.FrameStatus = HttpStatusCode.Forbidden;
        await devices.RefreshAsync(8603);
        Check(devices.State == DeviceListState.Failed && devices.Error.Contains("403"),
            "a rejected frame is reported as failure rather than an empty successful list");
        fixture.StatusCode = HttpStatusCode.ServiceUnavailable;
        await devices.RefreshAsync(8603);
        Check(devices.State == DeviceListState.Failed && devices.Error.Contains("503"),
            "status-page errors retain the HTTP code");
    }
    fixture.StatusCode = HttpStatusCode.OK;
    fixture.FrameStatus = HttpStatusCode.OK;
    Check((await shared.GetOnlineDevicesAsync(8603)).Success, "disposing the coordinator does not dispose the shared client");
}
using (var separate = new PortalClient(fixture.CreateTransport))
    Check(!(await separate.GetOnlineDevicesAsync(8603)).Success,
        "regression fixture rejects a second unauthenticated client");

using (var boundHandler = PhysicalNetworkSelector.ConfigureHandler(new SocketsHttpHandler()))
{
    Check(!boundHandler.UseProxy && boundHandler.Proxy is null && boundHandler.ConnectCallback is not null,
        "portal HTTP handler disables system proxy and installs physical NIC ConnectCallback");
}

// 3. 实时在线出口按门户返回账号的后缀判定：无后缀（或 @campus/@edu）= 校园网直连，@unicom = 联通，@mobile = 移动，@telecom = 电信
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436", Operator.Unicom) == Operator.Campus,
    "no-suffix portal account resolves to Campus despite configured fallback");
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436@unicom", Operator.Mobile) == Operator.Unicom,
    "@unicom portal account resolves to Unicom");
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436@mobile", Operator.Campus) == Operator.Mobile,
    "@mobile portal account resolves to Mobile");
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436@telecom", Operator.Campus) == Operator.Telecom,
    "@telecom portal account resolves to Telecom");
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436@UNiCom ", Operator.Mobile) == Operator.Unicom,
    "mixed-case and trailing whitespace portal suffix is normalized");
Check(PortalClient.ResolveOperatorFromPortalAccount("20263436@campus", Operator.Mobile) == Operator.Campus
    && PortalClient.ResolveOperatorFromPortalAccount("20263436@edu", Operator.Mobile) == Operator.Campus,
    "@campus and @edu portal suffixes resolve to Campus");
Check(PortalClient.ResolveOperatorFromPortalAccount(null, Operator.Unicom) == Operator.Unicom
    && PortalClient.ResolveOperatorFromPortalAccount("   ", Operator.Mobile) == Operator.Mobile,
    "missing portal account preserves configured fallback");

using (var alreadyOnlineUnicom = new PortalClient(_ => new Transport((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("当前登录账号: fixture-user@unicom 当前IP: 10.0.0.2 登录时间: 2026-12-09 10:00:00") }))))
{
    var r = await alreadyOnlineUnicom.LoginAsync(8603, "fixture-user", "pw", Operator.Mobile, force: true);
    Check(r.Success && r.AlreadyOnline && r.Account == "fixture-user@unicom"
        && PortalClient.ResolveOperatorFromPortalAccount(r.Account, Operator.Campus) == Operator.Unicom,
        "already-online /login response preserves portal account and resolves Unicom");
}

using (var alreadyOnlineCampus = new PortalClient(_ => new Transport((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("当前登录账号: fixture-user 当前IP: 10.0.0.3 登录时间: 2026-12-09 10:00:00") }))))
{
    var r = await alreadyOnlineCampus.LoginAsync(8603, "fixture-user@mobile", "pw", Operator.Mobile, force: true);
    Check(r.Success && r.AlreadyOnline && r.Account == "fixture-user"
        && PortalClient.ResolveOperatorFromPortalAccount(r.Account, Operator.Mobile) == Operator.Campus,
        "already-online /login response without suffix resolves to Campus despite configured Mobile");
}

// 1. 端口轮转兜底：在 8601 登录后，经 8602 刷新设备列表时应自动回查已认证的 8601
var rotation = new PortRotationFixture();
using (var client = new PortalClient(rotation.CreateTransport))
{
    var loginRes = await client.LoginAsync(8601, "fixture-user", "fixture-password", Operator.Campus);
    Check(loginRes.Success, "login on port 8601 succeeds");
    using var devices = new DeviceManager(EventDispatcher.Inline, client, ownsClient: false);
    await devices.RefreshAsync(8602);
    Check(devices.State == DeviceListState.Ready && devices.Port == 8601 && devices.Devices.Count == 1,
        "device refresh falls back to authenticated port after port rotation");
}

// 2. 无 cookie 时通过 GET /snnuportal/login 自动引导会话并解析（含干扰 iframe、不带引号属性与 GB18030 设备页）
var bootstrap = new BootstrapFixture();
using (var client = new PortalClient(bootstrap.CreateTransport))
{
    var list = await client.GetOnlineDevicesAsync(8603);
    Check(list.Success && list.Devices.Count == 1 && list.Devices[0].DeviceName == "中文电脑",
        "device query bootstraps session via /login and parses unquoted iframe/tbody with GB18030");
}

// 3. 端口发现复用同一个无 Cookie 的 HttpClient，不在每次探测时重建 handler
{
    int createdPort80 = 0;
    using var client = new PortalClient(port =>
    {
        if (port == 80) createdPort80++;
        return new Transport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<script>window.location='http://202.117.144.205:8602/snnuportal/login.jsp'</script>")
        }));
    });
    var p1 = await client.DiscoverAssignedPortAsync();
    var p2 = await client.DiscoverAssignedPortAsync();
    Check(p1 == 8602 && p2 == 8602 && createdPort80 == 1,
        "port discovery reuses a single cookie-less HttpClient across calls");
}
Console.WriteLine($"{count} diagnostics checks passed.");
    }
}

sealed class Credentials : ICredentialSource
{
    public AppSettings Settings { get; } = new() { Account = "fixture-user" };
    public string LoadPassword() => "fixture-password";
    public string LoadRulePassword(string id) => "";
    public bool HasPassword => true;
}

sealed class SessionFixture
{
    public int FrameRequests;
    public string LastFrameQuery = "";
    public HttpStatusCode StatusCode = HttpStatusCode.OK;
    public HttpStatusCode FrameStatus = HttpStatusCode.OK;
    public HttpMessageHandler CreateTransport(int port)
    {
        bool authenticated = false;
        return new Transport((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Text(string html, HttpStatusCode code) => new(code)
                { Content = new StringContent(html, System.Text.Encoding.UTF8) };
            if (request.Method == HttpMethod.Post)
            {
                authenticated = true;
                return Task.FromResult(Text("当前登录账号: fixture-user", HttpStatusCode.OK));
            }
            if (path.Contains("auth_my_state"))
            {
                FrameRequests++;
                LastFrameQuery = request.RequestUri.Query;
                return Task.FromResult(Text("<html>empty authenticated device table</html>", FrameStatus));
            }
            if (path.Contains("userstatus"))
                return Task.FromResult(Text(authenticated
                    ? "当前登录账号: fixture-user <iframe src='../zili/auth_my_state.php?first=1&amp;second=2'></iframe>"
                    : "未认证", StatusCode));
            return Task.FromResult(Text("<form action='/snnuportal/login'><input name='account'><input type='password' name='password'></form>", HttpStatusCode.OK));
        });
    }
}

sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
}

sealed class PortRotationFixture
{
    public HttpMessageHandler CreateTransport(int port)
    {
        bool authenticated = false;
        return new Transport((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Text(string html) => new(HttpStatusCode.OK)
                { Content = new StringContent(html, System.Text.Encoding.UTF8) };
            if (port == 80)
                return Task.FromResult(Text("<script>window.location='http://202.117.144.205:8602/snnuportal/login.jsp'</script>"));
            if (request.Method == HttpMethod.Post && port == 8601)
            {
                authenticated = true;
                return Task.FromResult(Text("当前登录账号: fixture-user"));
            }
            if (path.Contains("auth_my_state"))
                return Task.FromResult(Text("<tbody id='ec_table_body'><tr><td>10.0.0.1</td><td>00:11:22:33:44:55</td><td>2026-12-01 12:00:00</td><td>PC</td><td>Dorm</td><td></td></tr></tbody>"));
            if (path.Contains("userstatus"))
                return Task.FromResult(Text(authenticated
                    ? "当前登录账号: fixture-user 当前IP: 10.0.0.1 <iframe src='../zili/auth_my_state.php'></iframe>"
                    : "未认证"));
            return Task.FromResult(Text("<form action='/snnuportal/login'><input name='account'><input type='password' name='password'></form>"));
        });
    }
}

sealed class BootstrapFixture
{
    public HttpMessageHandler CreateTransport(int port)
    {
        bool sessionReady = false;
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gb = System.Text.Encoding.GetEncoding("gb18030");
        return new Transport((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage GbText(string html) => new(HttpStatusCode.OK)
                { Content = new ByteArrayContent(gb.GetBytes(html)) };
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                sessionReady = true;
                return Task.FromResult(GbText("当前登录账号: fixture-user 当前IP: 10.0.0.8"));
            }
            if (path.Contains("auth_my_state"))
                return Task.FromResult(GbText("<tbody id=ec_table_body><tr><td>10.0.0.8</td><td>aa:bb:cc:dd:ee:01</td><td>2026-12-01 12:00:00</td><td>中文电脑</td><td>Lab</td><td></td></tr></tbody>"));
            if (path.Contains("userstatus"))
                return Task.FromResult(GbText(sessionReady
                    ? "当前登录账号: fixture-user 当前IP: 10.0.0.8 <iframe src='about:blank'></iframe><iframe src=../zili/auth_my_state.php?ts=1></iframe>"
                    : "未认证"));
            return Task.FromResult(GbText("未认证"));
        });
    }
}
