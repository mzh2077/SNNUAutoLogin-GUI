using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>运营商出口。Campus 表示不选择运营商（校内直连/教育网）。</summary>
public enum Operator
{
    Campus = 0,
    Mobile = 1,
    Unicom = 2,
    Telecom = 3
}

public sealed class LoginResult
{
    public bool Success { get; init; }
    public bool AlreadyOnline { get; init; }

    /// <summary>Portal 要求输入图形验证码（此时未提交登录）。</summary>
    public bool NeedCaptcha { get; init; }

    public string Message { get; init; } = "";
    public string? Account { get; init; }
    public string? Ip { get; init; }
    public string? LoginTime { get; init; }

    public static LoginResult Ok(string msg, string? acc = null, string? ip = null, string? time = null)
        => new() { Success = true, Message = msg, Account = acc, Ip = ip, LoginTime = time };

    public static LoginResult Online(string? acc, string? ip, string? time)
        => new() { Success = true, AlreadyOnline = true, Message = "已在线", Account = acc, Ip = ip, LoginTime = time };

    public static LoginResult Fail(string msg) => new() { Success = false, Message = msg };

    public static LoginResult Captcha(string msg) => new() { Success = false, NeedCaptcha = true, Message = msg };
}

/// <summary>一张验证码图片（原始字节，界面自行解码显示）。</summary>
public sealed record CaptchaImage(byte[] Bytes, string Hint);

/// <summary>登录页解析结果：提交地址、隐藏域与验证码相关元素。</summary>
internal sealed class LoginPage
{
    public Uri? BaseUri { get; init; }
    public string? FormAction { get; init; }
    public Dictionary<string, string> Hidden { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? CaptchaField { get; set; }
    public string? CaptchaImageUrl { get; set; }
    public bool AlreadyOnline { get; init; }
    public string? OnlineAccount { get; init; }
    public string? OnlineIp { get; init; }
    public string? OnlineTime { get; init; }
    public bool HasPasswordField { get; init; }
}

/// <summary>
/// 陕西师范大学校园网 Portal 客户端。
/// 协议：POST application/x-www-form-urlencoded 到 /snnuportal/login，
/// 字段 account / password / yys；认证结果按出口 IP 判定，页面为 GB2312 编码。
/// </summary>
public sealed class PortalClient : IDisposable, IOnlineDevicePortal
{
    internal const string PortalHost = "202.117.144.205";

    /// <summary>可选接入端口：不同端口对应不同接入方式（有线 / 无线 / 各运营商出口）。</summary>
    public static readonly int[] KnownPorts = { 8603, 8601, 8602, 8605, 8609, 8604, 8606, 8607, 8608, 8610, 8600 };

    /// <summary>端口是否在可选集合内。</summary>
    public static bool IsKnownPort(int port) => Array.IndexOf(KnownPorts, port) >= 0;

    /// <summary>
    /// 根据门户实时返回的在线账号后缀解析当前实际出口：
    /// 不带后缀（或 @campus / @edu / 空后缀）= 校园网直连，@unicom = 联通，@mobile = 移动，@telecom = 电信；
    /// 未登录或门户未返回账号时回退到默认/配置出口。
    /// </summary>
    public static Operator ResolveOperatorFromPortalAccount(string? account, Operator fallback)
    {
        if (string.IsNullOrWhiteSpace(account))
            return fallback;

        string trimmed = account.Trim();
        int at = trimmed.IndexOf('@');
        if (at < 0)
            return Operator.Campus;

        return trimmed[(at + 1)..].Trim().ToLowerInvariant() switch
        {
            "" or "campus" or "edu" => Operator.Campus,
            "unicom" => Operator.Unicom,
            "mobile" => Operator.Mobile,
            "telecom" => Operator.Telecom,
            _ => fallback
        };
    }

    /// <summary>指定端口下的门户根地址。</summary>
    private static string RootFor(int port) => $"http://{PortalHost}:{port}/snnuportal/";

    private static readonly Encoding Gb = CreateGbEncoding();

    /// <summary>
    /// 每个端口一个独立的 HttpClient。
    ///
    /// 关键点：CookieContainer **不按端口隔离**（同 host 不同端口会互相带 Cookie）。
    /// 校园网所有接入端口都在 202.117.144.205 上，如果共用一个 Cookie 容器，
    /// 「宿舍 Wi-Fi 的账号」会把会话带到「办公室网线的端口」上，多条连接规则的账号直接串味。
    /// 所以端口隔离的最小充分条件就是「每个端口一个 HttpClient」。
    /// </summary>
    private readonly ConcurrentDictionary<int, Lazy<HttpClient>> _clients = new();

    /// <summary>最近一次用过会话的端口：强制下线要走同一份 Cookie。</summary>
    private int _sessionPort = 8603;

    /// <summary>最近一次确认认证成功/已在线的端口：端口轮转后优先回查它。</summary>
    private int _authenticatedPort;

    /// <summary>最近一次解析到的登录页，按端口分开（不同端口的登录页不能混用）。</summary>
    private readonly ConcurrentDictionary<int, LoginPage?> _pages = new();

    private static Encoding CreateGbEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding("gb18030");
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private readonly Func<int, HttpMessageHandler>? _testTransport;

    public PortalClient() { }
    public event Action<string>? Diagnostics;
    private void Note(string message) { try { Diagnostics?.Invoke(message); } catch { } }

    internal PortalClient(Func<int, HttpMessageHandler> transport) => _testTransport = transport;

    /// <summary>取（或惰性创建）某个端口专属的 HttpClient。</summary>
    private HttpClient ClientFor(int port)
    {
        var lazy = _clients.GetOrAdd(port, p => new Lazy<HttpClient>(() => CreateClient(p), true));
        return lazy.Value;
    }

    private HttpClient CreateClient(int port)
    {
        var handler = _testTransport?.Invoke(port) ?? PhysicalNetworkSelector.ConfigureHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = true,
            CookieContainer = new CookieContainer(),   // 每个端口一份，端口之间互不串味
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        });

        var http = new HttpClient(new PortalRequestHandler(handler, Note))
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,*/*");
        return http;
    }

    /// <summary>检查 Portal 是否可达（即是否处在校园网环境）。</summary>
    public async Task<bool> IsPortalReachableAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, RootFor(port) + "login");
            using var resp = await ClientFor(port)
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 发现门户给本机分配的接入端口。
    ///
    /// 背景：访问 `http://202.117.144.205/`（不带端口）时，门户会回一段 JS
    /// `window.location='http://202.117.144.205:8601/snnuportal/login.jsp'`，
    /// 端口是**服务端按接入线路临时分配**的 —— 实测连续请求会得到 8601 / 8602 / 8603
    /// 不同的端口，而且与「有线还是无线」无关。
    ///
    /// 所以「让用户从下拉框里挑端口」这件事本身就是错的：
    /// 端口是门户给的，不是用户选的；用户真正能选的是**运营商出口**（表单里的 yys）。
    /// 这个方法把门户的分配结果读出来，程序自己跟着走。
    /// </summary>
    /// <returns>门户分配的端口；读不到时返回 null。</returns>
    public async Task<int?> DiscoverAssignedPortAsync(CancellationToken ct = default)
    {
        try
        {
            // 走一个不带端口的临时客户端：这里只需要读那段跳转 JS，
            // 不需要（也不应该）建立门户会话 —— 真正的会话在业务端口上建立。
            using var handler = _testTransport?.Invoke(80) ?? PhysicalNetworkSelector.ConfigureHandler(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(6)
            });
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            using var resp = await http.GetAsync(DiscoveryUrl, ct).ConfigureAwait(false);
            Note($"PORT discovery {DiscoveryUrl} HTTP {(int)resp.StatusCode}");
            var html = await ReadHtmlAsync(resp, ct).ConfigureAwait(false);

            // 形如 http://202.117.144.205:8601/snnuportal/login.jsp
            var m = Regex.Match(html, @"https?://" + Regex.Escape(PortalHost) + @":(\d{2,5})",
                RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int port) && IsKnownPort(port))
                return port;

            // 兜底：万一是相对路径或别的写法，取第一个像端口的数字
            var m2 = Regex.Match(html, @"location\s*=\s*['""][^'""]*:(\d{2,5})", RegexOptions.IgnoreCase);
            if (m2.Success && int.TryParse(m2.Groups[1].Value, out int p2) && IsKnownPort(p2))
                return p2;

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>门户根路径（不带端口）—— 门户在这里告诉我们该走哪个端口。</summary>
    public static string DiscoveryUrl => $"http://{PortalHost}/";

    /// <summary>查询当前出口是否已认证在线。</summary>
    public async Task<LoginResult> GetStatusAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var resp = await ClientFor(port)
                .GetAsync(RootFor(port) + "userstatus.jsp", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return LoginResult.Fail($"Portal 状态查询返回 HTTP {(int)resp.StatusCode}");

            var html = await ReadHtmlAsync(resp, ct).ConfigureAwait(false);

            if (html.Contains("当前登录账号", StringComparison.Ordinal))
            {
                Volatile.Write(ref _authenticatedPort, port);
                Interlocked.Exchange(ref _sessionPort, port);
                var (acc, ip, time) = ExtractOnlineFields(html);
                return LoginResult.Online(acc, ip, time);
            }

            return LoginResult.Fail("未认证");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LoginResult.Fail("连接超时");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LoginResult.Fail(Describe(ex));
        }
    }

    /// <summary>
    /// 取当前账号下的在线设备列表。
    ///
    /// 协议：userstatus.jsp 页面里嵌了一个 iframe（zili/auth_my_state.php），设备表格在 iframe 里。
    /// 实际校园网环境下，门户根路径每隔一会儿可能轮转到另一个接入端口（不同端口各自隔离 Cookie），
    /// 或刚开机已在线时直接访问 userstatus.jsp 还没建好 Tomcat 会话；因此按
    /// 「目标端口（含一次 login 会话引导）→ 已认证端口 → 门户分配端口 → 主端口兜底」顺序查询。
    /// </summary>
    public async Task<DeviceListResult> GetOnlineDevicesAsync(int port, CancellationToken ct = default)
    {
        var (primary, frameFailed) = await TryGetOnlineDevicesOnPortAsync(port, ct).ConfigureAwait(false);
        if (primary.Success || frameFailed) return primary;

        var tried = new HashSet<int> { port };

        int authPort = Volatile.Read(ref _authenticatedPort);
        if (authPort > 0 && tried.Add(authPort))
        {
            var (res, f) = await TryGetOnlineDevicesOnPortAsync(authPort, ct).ConfigureAwait(false);
            if (res.Success || f) return res;
        }

        int? discovered = await DiscoverAssignedPortAsync(ct).ConfigureAwait(false);
        if (discovered is > 0 && tried.Add(discovered.Value))
        {
            var (res, f) = await TryGetOnlineDevicesOnPortAsync(discovered.Value, ct).ConfigureAwait(false);
            if (res.Success || f) return res;
        }

        if (_testTransport is null)
        {
            foreach (int candidate in new[] { 8603, 8601, 8602 })
            {
                if (!tried.Add(candidate)) continue;
                var (res, f) = await TryGetOnlineDevicesOnPortAsync(candidate, ct).ConfigureAwait(false);
                if (res.Success || f) return res;
            }
        }

        return primary;
    }

    private async Task<(DeviceListResult Result, bool FrameFailed)> TryGetOnlineDevicesOnPortAsync(int port, CancellationToken ct)
    {
        try
        {
            using var resp = await ClientFor(port)
                .GetAsync(RootFor(port) + "userstatus.jsp", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (DeviceListResult.Fail($"设备状态页返回 HTTP {(int)resp.StatusCode}"), false);

            var html = await ReadHtmlAsync(resp, ct).ConfigureAwait(false);

            var currentIp = Match(html, @"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
            var frameUrl = ExtractDeviceFrameUrl(html);
            var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(RootFor(port) + "userstatus.jsp");

            // 若已有外网认证（BRAS IP 绑定），直接打 userstatus.jsp 可能因为没有 Tomcat 会话而缺 iframe；
            // 访问一次 /snnuportal/login 会按 IP 自动恢复会话并跳回在线页。
            if (string.IsNullOrEmpty(frameUrl))
            {
                using var loginResp = await ClientFor(port)
                    .GetAsync(RootFor(port) + "login", ct).ConfigureAwait(false);
                if (loginResp.IsSuccessStatusCode)
                {
                    var loginHtml = await ReadHtmlAsync(loginResp, ct).ConfigureAwait(false);
                    frameUrl = ExtractDeviceFrameUrl(loginHtml);
                    currentIp ??= Match(loginHtml, @"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
                    baseUri = loginResp.RequestMessage?.RequestUri ?? baseUri;

                    if (string.IsNullOrEmpty(frameUrl) && loginHtml.Contains("当前登录账号", StringComparison.Ordinal))
                    {
                        using var retryResp = await ClientFor(port)
                            .GetAsync(RootFor(port) + "userstatus.jsp", ct).ConfigureAwait(false);
                        if (retryResp.IsSuccessStatusCode)
                        {
                            var retryHtml = await ReadHtmlAsync(retryResp, ct).ConfigureAwait(false);
                            frameUrl = ExtractDeviceFrameUrl(retryHtml);
                            currentIp ??= Match(retryHtml, @"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
                            baseUri = retryResp.RequestMessage?.RequestUri ?? baseUri;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(frameUrl))
            {
                Note($"DEVICE parse port={port} status={(int)resp.StatusCode} html_chars={html.Length} missing_iframe=true");
                return (DeviceListResult.Fail("未认证，无法获取在线设备"), false);
            }

            // Resolve relative iframe paths and HTML-encoded query separators against the
            // actual status page. Keep the authenticated client/cookies for the frame request.
            if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(frameUrl), out var frameUri)
                || !PortalRequestHandler.IsPortalAddress(frameUri))
                return (DeviceListResult.Fail("设备列表地址无效或不属于认证门户"), true);
            frameUrl = frameUri.AbsoluteUri;
            using var frameResp = await ClientFor(port).GetAsync(frameUri, ct).ConfigureAwait(false);
            if (!frameResp.IsSuccessStatusCode)
                return (DeviceListResult.Fail($"设备列表页返回 HTTP {(int)frameResp.StatusCode}"), true);

            var frameHtml = await ReadFrameHtmlAsync(frameResp, ct).ConfigureAwait(false);
            var devices = DeviceListParser.Parse(frameHtml, currentIp);

            Interlocked.Exchange(ref _sessionPort, port);
            Volatile.Write(ref _authenticatedPort, port);
            Note($"DEVICE parse port={port} status={(int)frameResp.StatusCode} chars={frameHtml.Length} devices={devices.Count}");
            return (DeviceListResult.Ok(devices, frameUrl, port), false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (DeviceListResult.Fail("连接超时"), false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Note($"DEVICE failure port={port}\n{ex}");
            return (DeviceListResult.Fail(Describe(ex)), false);
        }
    }

    /// <summary>
    /// 强制下线某台设备（别的会话）。
    /// 走在线控制页自己的 type=dm 接口，成功后由调用方刷新列表。
    ///
    /// 走的是「最近一次拉过设备列表的那个端口」的会话 —— 在线控制页的地址里
    /// 没有门户端口，只能靠记住上一次用的端口来找到正确的 Cookie 容器。
    /// </summary>
    public Task<bool> ForceOfflineAsync(string frameUrl, string sessionId, CancellationToken ct = default)
        => ForceOfflineAsync(Volatile.Read(ref _sessionPort), frameUrl, sessionId, ct);

    public async Task<bool> ForceOfflineAsync(int port, string frameUrl, string sessionId, CancellationToken ct = default)
    {
        try
        {
            var url = DeviceListParser.BuildForceOfflineUrl(frameUrl, sessionId);
            using var resp = await ClientFor(port)
                .GetAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 断开本机当前这条连接。
    /// 对应门户 userstatus.jsp 底部那个「断开连接」按钮（logoff）。
    /// </summary>
    public async Task<bool> DisconnectAsync(int port, CancellationToken ct = default)
    {
        try
        {
            Interlocked.Exchange(ref _sessionPort, port);

            var url = DeviceListParser.BuildDisconnectUrl(RootFor(port));
            using var resp = await ClientFor(port).GetAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>执行登录（无验证码路径）。</summary>
    public Task<LoginResult> LoginAsync(
        int port, string account, string password, Operator op, CancellationToken ct = default, bool force = false)
        => LoginInternalAsync(port, account, password, op, null, ct, force);

    /// <summary>执行登录，带上用户填写的图形验证码。</summary>
    public Task<LoginResult> LoginAsync(
        int port, string account, string password, Operator op, string captcha,
        CancellationToken ct = default, bool force = false)
        => LoginInternalAsync(port, account, password, op, captcha, ct, force);

    /// <summary>
    /// 登录主流程：先看是否已在线 → 抓登录页 → 需要验证码且没提供就返回 NeedCaptcha
    /// → 按页面里的 action + 隐藏域提交 → 判定结果。
    ///
    /// <paramref name="force"/> 为真时跳过「已在线就返回」的快捷路径 ——
    /// 守卫断开本机连接后要求换一条新会话，这时不能被旧会话的在线状态挡住。
    /// </summary>
    private async Task<LoginResult> LoginInternalAsync(
        int port, string account, string password, Operator op, string? captcha, CancellationToken ct, bool force)
    {
        if (string.IsNullOrWhiteSpace(account)) return LoginResult.Fail("账号不能为空");
        if (string.IsNullOrEmpty(password)) return LoginResult.Fail("密码不能为空");

        account = account.Trim();

        // 账号自带 @mobile / @unicom / @telecom 后缀时，用后缀覆盖出口设置
        var yys = op switch
        {
            Operator.Mobile => "mobile",
            Operator.Unicom => "unicom",
            Operator.Telecom => "telecom",
            _ => ""
        };

        var at = account.IndexOf('@');
        if (at > 0)
        {
            var suffix = account[(at + 1)..].Trim().ToLowerInvariant();
            if (suffix is "mobile" or "unicom" or "telecom" or "campus" or "edu")
            {
                account = account[..at];
                yys = suffix is "campus" or "edu" ? "" : suffix;
            }
        }

        // 先探测：已在线则直接返回（强制重登时跳过，走完整登录流程）
        if (!force && string.IsNullOrWhiteSpace(captcha))
        {
            var status = await GetStatusAsync(port, ct).ConfigureAwait(false);
            if (status.Success) return status;
        }

        LoginPage? page;
        try
        {
            page = !string.IsNullOrWhiteSpace(captcha) && _pages.TryGetValue(port, out var challenge)
                ? challenge
                : await LoadLoginPageAsync(port, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LoginResult.Fail("连接超时");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LoginResult.Fail(Describe(ex));
        }

        if (page is null) return LoginResult.Fail("无法解析登录页（Portal 可能已改版）");
        if (page.AlreadyOnline)
        {
            Volatile.Write(ref _authenticatedPort, port);
            Interlocked.Exchange(ref _sessionPort, port);
            return LoginResult.Online(page.OnlineAccount, page.OnlineIp, page.OnlineTime);
        }

        if (!page.HasPasswordField && page.CaptchaField is null)
            return LoginResult.Fail("登录页里没有密码输入框（Portal 可能已改版）");

        // 页面带验证码但本次没带：不提交，先把需求抛给界面
        if (page.CaptchaField is { Length: > 0 } captchaField && string.IsNullOrWhiteSpace(captcha))
            return LoginResult.Captcha("本次登录需要输入图片验证码");

        var form = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 登录页里的隐藏域（NAS 参数、跳转地址等）原样带上，不同接入点差别很大
        foreach (var kv in page.Hidden)
        {
            if (kv.Key.Equals("account", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Equals("password", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Equals("checkcode", StringComparison.OrdinalIgnoreCase))
                continue;

            form[kv.Key] = kv.Value;
        }

        form["account"] = account;
        form["password"] = password;
        if (yys.Length > 0) form["yys"] = yys;

        if (page.CaptchaField is { Length: > 0 } cf && !string.IsNullOrWhiteSpace(captcha))
            form[cf] = captcha.Trim();

        // 把登录页 URL 上的 NAS 参数也补一份（有的接入点只认 query 里的值）
        foreach (var kv in ParseQuery(page.BaseUri?.Query ?? ""))
        {
            if (!form.ContainsKey(kv.Key)) form[kv.Key] = kv.Value;
        }

        var endpoints = new List<string>();
        if (Uri.TryCreate(page.FormAction, UriKind.Absolute, out var action)
            && PortalRequestHandler.CanSendForm(action, new Uri(RootFor(port))))
            endpoints.Add(action.AbsoluteUri);
        endpoints.Add(RootFor(port) + "login");
        endpoints.Add(RootFor(port) + "login.jsp");

        string lastError = "登录失败";

        foreach (var url in endpoints.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var content = new StringContent(BuildFormBody(form), Gb, "application/x-www-form-urlencoded");
                using var resp = await ClientFor(port).PostAsync(url, content, ct).ConfigureAwait(false);
                var html = await ReadHtmlAsync(resp, ct).ConfigureAwait(false);

                if (html.Contains("当前登录账号", StringComparison.Ordinal))
                {
                    Volatile.Write(ref _authenticatedPort, port);
                    Interlocked.Exchange(ref _sessionPort, port);
                    var (parsedAcc, ip, time) = ExtractOnlineFields(html);
                    var acc = parsedAcc ?? (yys.Length > 0 ? $"{account}@{yys}" : account);
                    return LoginResult.Ok("登录成功", acc, ip, time);
                }

                var extractedError = ExtractError(html);
                if (extractedError is not null) lastError = extractedError;

                // 还要求填验证码 => 上一次的码不对或已过期
                var again = ParseLoginPage(html, resp.RequestMessage?.RequestUri);
                if (again.CaptchaField is { Length: > 0 })
                {
                    _pages[port] = again;
                    return LoginResult.Captcha(lastError.Contains("验证码", StringComparison.Ordinal)
                        ? "验证码不正确，已刷新，请重新输入"
                        : lastError);
                }

                // 门户已明确返回认证错误 => 无需向其他备用端点重复提交，避免叠加失败次数
                if (extractedError is not null)
                    break;

                // 表单仍在 => 该端点不是登录处理入口，试下一个
                if (!Regex.IsMatch(html, @"name\s*=\s*[""']?password", RegexOptions.IgnoreCase))
                    break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return LoginResult.Fail("连接超时");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = Describe(ex);
            }
        }

        // 最后确认一次真实状态（有的实现登录成功但页面跳转延迟）
        var verify = await GetStatusAsync(port, ct).ConfigureAwait(false);
        if (verify.Success) return verify;

        return LoginResult.Fail(lastError);
    }

    /// <summary>
    /// 取一张验证码图片。每次都重新拉一遍登录页，保证「图片 → 提交」落在同一个会话里
    /// （验证码是按会话存的，中间夹一次别的请求就可能被重置）。
    /// </summary>
    public async Task<CaptchaImage?> FetchCaptchaAsync(int port, CancellationToken ct = default)
    {
        try
        {
            var page = await LoadLoginPageAsync(port, ct).ConfigureAwait(false);
            if (page is null || page.AlreadyOnline) return null;

            if (string.IsNullOrEmpty(page.CaptchaImageUrl)) return null;

            using var resp = await ClientFor(port).GetAsync(page.CaptchaImageUrl, ct).ConfigureAwait(false);
            var media = resp.Content.Headers.ContentType?.MediaType ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

            // 会话失效时这个地址会返回登录页 HTML，不能当图片显示
            if (bytes.Length < 64 || !media.StartsWith("image", StringComparison.OrdinalIgnoreCase))
                return null;

            return new CaptchaImage(bytes, "看不清可以点「换一张」");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<LoginPage?> LoadLoginPageAsync(int port, CancellationToken ct)
    {
        using var resp = await ClientFor(port).GetAsync(RootFor(port) + "login", ct).ConfigureAwait(false);
        var html = await ReadHtmlAsync(resp, ct).ConfigureAwait(false);

        if (html.Contains("当前登录账号", StringComparison.Ordinal))
        {
            var (acc, ip, time) = ExtractOnlineFields(html);
            return new LoginPage
            {
                BaseUri = resp.RequestMessage?.RequestUri,
                AlreadyOnline = true,
                OnlineAccount = acc,
                OnlineIp = ip,
                OnlineTime = time
            };
        }

        var page = ParseLoginPage(html, resp.RequestMessage?.RequestUri);
        _pages[port] = page;
        return page;
    }

    // ────────────────────────── 登录页解析 ──────────────────────────

    private static readonly Regex TagRegex = new(@"<(input|img|form)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AttrRegex = new(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*([""'])(.*?)\2|([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*([^\s""'>]+)", RegexOptions.Compiled);

    /// <summary>
    /// 不依赖具体 Portal 模板：从 HTML 里找出表单地址、隐藏域，以及验证码的输入名与图片地址。
    /// 各校 Portal / NAS 页面写法差别很大，靠「属性名像不像验证码」来认比写死选择器可靠。
    /// </summary>
    internal static LoginPage ParseLoginPage(string html, Uri? baseUri)
    {
        string? formAction = null;
        bool hasPassword = false;
        string? captchaField = null;
        string? captchaImg = null;

        foreach (Match m in TagRegex.Matches(html))
        {
            var tag = m.Groups[1].Value.ToLowerInvariant();
            var attrs = ParseAttributes(m.Value);

            if (tag == "form")
            {
                if (formAction is null && attrs.TryGetValue("action", out var a) && !string.IsNullOrWhiteSpace(a))
                    formAction = a;
                continue;
            }

            if (tag == "input")
            {
                attrs.TryGetValue("name", out var name);
                attrs.TryGetValue("type", out var type);

                // 隐藏域在下面统一收集，不参与密码框或可见验证码输入框识别
                if (string.Equals(type, "hidden", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(name, "password", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "password", StringComparison.OrdinalIgnoreCase))
                    hasPassword = true;

                if (captchaField is null && !string.IsNullOrWhiteSpace(name) && LooksLikeCaptcha(name))
                    captchaField = name;
                continue;
            }

            // img：src 里带 code / captcha / rand 之类字样
            if (tag == "img" && captchaImg is null
                && attrs.TryGetValue("src", out var src) && !string.IsNullOrWhiteSpace(src)
                && LooksLikeCaptcha(src))
                captchaImg = Absolute(baseUri, src);
        }

        // 隐藏域（name + value 同时存在）
        var hidden = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TagRegex.Matches(html))
        {
            if (!m.Groups[1].Value.Equals("input", StringComparison.OrdinalIgnoreCase)) continue;
            var attrs = ParseAttributes(m.Value);
            if (!attrs.TryGetValue("type", out var t) || !t.Equals("hidden", StringComparison.OrdinalIgnoreCase)) continue;
            if (!attrs.TryGetValue("name", out var n) || string.IsNullOrWhiteSpace(n)) continue;

            hidden[n] = attrs.TryGetValue("value", out var v) ? v : "";
        }

        var page = new LoginPage
        {
            BaseUri = baseUri,
            FormAction = Absolute(baseUri, formAction),
            CaptchaField = captchaField,
            CaptchaImageUrl = captchaImg,
            HasPasswordField = hasPassword
        };

        foreach (var kv in hidden) page.Hidden[kv.Key] = kv.Value;

        return page;
    }

    private static bool LooksLikeCaptcha(string text)
    {
        var s = text.ToLowerInvariant();
        return s.Contains("checkcode") || s.Contains("captcha") || s.Contains("verifycode")
            || s.Contains("vcode") || s.Contains("authcode") || s.Contains("randcode")
            || s.Contains("/code") || s.Contains("code=") || s.Contains("validatecode");
    }

    private static Dictionary<string, string> ParseAttributes(string tag)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in AttrRegex.Matches(tag))
        {
            var key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
            var val = m.Groups[1].Success ? m.Groups[3].Value : m.Groups[5].Value;
            if (string.IsNullOrEmpty(key)) continue;

            dict[key] = WebUtility.HtmlDecode(val);
        }

        return dict;
    }

    private static string? Absolute(Uri? baseUri, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();

        if (!url.StartsWith("/", StringComparison.Ordinal)
            && Uri.TryCreate(url, UriKind.Absolute, out var abs))
            return abs.Scheme is "http" or "https" ? abs.ToString() : null;
        if (baseUri is null) return url;

        return Uri.TryCreate(baseUri, url, out var rel) ? rel.ToString() : url;
    }

    private static string BuildFormBody(Dictionary<string, string> form)
    {
        var sb = new StringBuilder();
        foreach (var kv in form)
        {
            if (kv.Value is null) continue;
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value));
        }
        return sb.ToString();
    }

    private static readonly Regex IframeTagRegex = new(@"<iframe\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? ExtractDeviceFrameUrl(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;

        string? firstCandidate = null;
        foreach (Match m in IframeTagRegex.Matches(html))
        {
            var attrs = ParseAttributes(m.Value);
            if (!attrs.TryGetValue("src", out var src)) continue;

            src = src.Trim();
            if (src.Length == 0
                || src.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)
                || src.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                continue;

            if (src.Contains("auth_my_state", StringComparison.OrdinalIgnoreCase)
                || src.Contains("/zili/", StringComparison.OrdinalIgnoreCase))
                return src;

            firstCandidate ??= src;
        }
        return firstCandidate;
    }

    private static Task<string> ReadHtmlAsync(HttpResponseMessage resp, CancellationToken ct) =>
        ReadTextAsync(resp, Gb, Encoding.UTF8, ct);

    private static Task<string> ReadFrameHtmlAsync(HttpResponseMessage resp, CancellationToken ct) =>
        ReadTextAsync(resp, Encoding.UTF8, Gb, ct);

    private static async Task<string> ReadTextAsync(
        HttpResponseMessage resp, Encoding defaultEncoding, Encoding fallbackEncoding, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0) return string.Empty;

        var encoding = defaultEncoding;
        var charset = resp.Content.Headers.ContentType?.CharSet?.Trim(' ', '"', '\'');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { encoding = Encoding.GetEncoding(charset); }
            catch (ArgumentException) { /* Unknown declarations retain the portal's default fallback. */ }
        }
        var text = encoding.GetString(bytes);
        if (text.Contains('\uFFFD'))
        {
            var alt = fallbackEncoding.GetString(bytes);
            if (!alt.Contains('\uFFFD')) return alt;
        }
        return text;
    }

    private static IEnumerable<KeyValuePair<string, string>> ParseQuery(string query)
    {
        var list = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(query)) return list;
        var q = query.TrimStart('?');
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            var k = Uri.UnescapeDataString(part[..idx]);
            var v = Uri.UnescapeDataString(part[(idx + 1)..]);
            list.Add(new KeyValuePair<string, string>(k, v));
        }
        return list;
    }

    private static (string? Account, string? Ip, string? Time) ExtractOnlineFields(string html) =>
        (Match(html, @"当前登录账号[：:]\s*(?:<[^>]+>\s*)*([^<\s]+)"),
         Match(html, @"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})"),
         Match(html, @"登录时间[：:]\s*(?:<[^>]+>\s*)*([0-9]{4}-[0-9]{2}-[0-9]{2}\s+[0-9]{2}:[0-9]{2}:[0-9]{2})"));

    private static string? Match(string html, string pattern)
    {
        var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value.Trim()) : null;
    }

    /// <summary>从 Portal 返回的页面里提取人话错误信息。</summary>
    private static string? ExtractError(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;

        var m = Regex.Match(html, @"alert\s*\(\s*[""']([^""']{2,80})[""']", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;

        var known = new[]
        {
            "密码错误", "密码不正确", "账号不存在", "用户名不存在", "账号或密码",
            "已欠费", "余额不足", "已达到", "超过", "停机", "被锁定", "验证码错误",
            "认证失败", "登录失败", "该账号", "不在服务范围", "绑定"
        };
        var plain = Regex.Replace(html, "<script[\\s\\S]*?</script>", " ");
        plain = Regex.Replace(plain, "<[^>]+>", " ");
        plain = WebUtility.HtmlDecode(plain);
        plain = Regex.Replace(plain, "\\s+", " ").Trim();

        foreach (var k in known)
        {
            var i = plain.IndexOf(k, StringComparison.Ordinal);
            if (i < 0) continue;
            var start = Math.Max(0, i - 20);
            var len = Math.Min(plain.Length - start, 60);
            return plain.Substring(start, len).Trim();
        }
        return null;
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException hre when hre.InnerException is System.Net.Sockets.SocketException => "无法连接 Portal（检查是否已接入校园网）",
        HttpRequestException => "无法连接 Portal（检查是否已接入校园网）",
        TaskCanceledException => "连接超时",
        _ => ex.Message
    };

    public void Dispose()
    {
        foreach (var lazy in _clients.Values)
        {
            try
            {
                if (lazy.IsValueCreated) lazy.Value.Dispose();
            }
            catch { }
        }
        _clients.Clear();
    }
}
