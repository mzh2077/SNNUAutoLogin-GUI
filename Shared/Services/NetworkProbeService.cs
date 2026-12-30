using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>探测使用的传输方式。由目标地址的形态决定，界面上不暴露这个选项。</summary>
public enum ProbeTransport
{
    /// <summary>ICMP（目标是 IP 字面量）。</summary>
    Icmp = 0,

    /// <summary>HTTP（目标是域名或 URL）。</summary>
    Http = 1
}

/// <summary>一次探测的结果。</summary>
public sealed record ProbeResult
{
    /// <summary>是否探测通过。</summary>
    public bool Success { get; init; }

    /// <summary>耗时（毫秒）。</summary>
    public long LatencyMs { get; init; }

    /// <summary>人话描述，写入日志与卡片。</summary>
    public string Detail { get; init; } = "";

    /// <summary>实际使用的传输方式。</summary>
    public ProbeTransport Transport { get; init; }
}

/// <summary>
/// 独立外网探测：判断这台机器「现在到底能不能出网」。
///
/// 和门户认证状态是两回事 —— 门户说「已连接」不代表真的能访问外网，
/// 会话挂着但出口已经废掉的情况在校园网里很常见。
/// </summary>
public interface INetworkProbe
{
    /// <summary>
    /// 按目标地址与超时做一次出网探测。
    /// 任何异常都转成失败结果，不向调用方抛。
    /// </summary>
    Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, CancellationToken ct);

    /// <summary>允许调用方按用户设置控制是否启用系统代理兜底；默认退回 <see cref="ProbeAsync(string, TimeSpan, CancellationToken)"/>。</summary>
    Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, bool allowProxyFallback, CancellationToken ct)
        => ProbeAsync(target, timeout, ct);
}

/// <summary>
/// 探测服务实现。
///
/// 协议由目标地址形态隐含：IP 字面量走 ICMP，域名或 URL 走 HTTP。
/// 这样用户换一下目标地址就等于换协议，既不用在界面上多一个下拉框，
/// 也能绕开「校园网屏蔽 ICMP」和「Web 认证门户劫持 HTTP」两种坑。
/// </summary>
public sealed class NetworkProbeService : INetworkProbe, IDisposable
{
    /// <summary>
    /// 默认探测目标：学校官网 www.snnu.edu.cn。
    ///
    /// 用域名（而不是 IP 字面量）意味着走 HTTP —— 校园网普遍屏蔽 ICMP，
    /// 用域名还能顺带验证 DNS 解析是否正常，比 ping 某个公网 IP 更贴近
    /// 「能不能上网」这件事本身。
    /// </summary>
    public const string DefaultTarget = "www.snnu.edu.cn";
    public const string DefaultExternalTarget = "www.baidu.com";

    /// <summary>
    /// 旧版默认外网备用端点（仅国内 204，全局/TUN 代理下易误判）。
    /// 用于识别「未自定义过」的老配置并平滑迁移到国内外双栈默认值。
    /// </summary>
    public const string LegacyFallbackExternalTargets =
        "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204";

    /// <summary>
    /// 默认外网探测备用端点（国内外双栈高可用 HTTPS 204 连通性检测地址，无大页面与反爬重定向）。
    /// 兼顾直连与全局/TUN/系统代理场景；用户可在设置中自由修改或留空关闭备用探测。
    /// </summary>
    public const string DefaultFallbackExternalTargets =
        "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204, https://cp.cloudflare.com/generate_204, https://www.gstatic.com/generate_204";

    public static readonly System.Collections.Generic.IReadOnlyList<string> FallbackExternalTargets =
    [
        "https://connect.rom.miui.com/generate_204",
        "https://connectivitycheck.platform.hicloud.com/generate_204",
        "https://cp.cloudflare.com/generate_204",
        "https://www.gstatic.com/generate_204"
    ];

    private static readonly char[] TargetListSeparators = [',', ';', '\r', '\n'];

    /// <summary>将逗号、分号或换行分隔的备用目标字符串解析为合法目标列表（最多 5 条）。</summary>
    public static System.Collections.Generic.IReadOnlyList<string> ParseTargetList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        var list = new System.Collections.Generic.List<string>();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(TargetListSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            string item = part.Trim();
            if (!IsValidTarget(item)) continue;
            if (seen.Add(item))
                list.Add(item);
            if (list.Count >= 5) break;
        }
        return list;
    }

    /// <summary>将备用目标列表规整为标准逗号分隔字符串（允许为空字符串，表示关闭备用探测）。</summary>
    public static string NormalizeTargetList(string? raw)
        => string.Join(", ", ParseTargetList(raw));

    /// <summary>
    /// 加载配置时规整备用外网探测目标：null 或与旧版纯国内默认值一致时自动升级到国内外双栈默认值，
    /// 用户主动清空（""）或自定义的内容原样保留。
    /// </summary>
    public static string NormalizeOrMigrateFallbackTargets(string? raw)
    {
        if (raw is null)
            return DefaultFallbackExternalTargets;

        string normalized = NormalizeTargetList(raw);
        return string.Equals(normalized, LegacyFallbackExternalTargets, StringComparison.OrdinalIgnoreCase)
            ? DefaultFallbackExternalTargets
            : normalized;
    }

    /// <summary>
    /// 旧版默认探测目标（公网 DNS）。留着只为识别「还没自定义过」的老配置，
    /// 迁移到 <see cref="DefaultTarget"/> 后就不再出现。
    /// </summary>
    public const string LegacyDefaultTarget = "223.5.5.5";

    /// <summary>默认探测超时（秒）。</summary>
    public const int DefaultTimeoutSeconds = 3;

    /// <summary>系统代理兜底路径的最小超时：经代理节点 TLS 握手时避免 3 秒预算过早误判。</summary>
    private static readonly TimeSpan ProxyFallbackMinTimeout = TimeSpan.FromSeconds(5);

    private const string ProbeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly HttpClient? _proxyHttp;
    private readonly Func<Uri, bool> _hasSystemProxy;
    private bool _disposed;

    public NetworkProbeService() : this(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,   // 门户会把请求 302 到登录页，跟随重定向会把「被劫持」当成「能出网」
            UseProxy = false,             // 默认直连，避免内网门户/校内目标被系统代理绕偏
            Proxy = null,
            ConnectTimeout = Timeout.InfiniteTimeSpan,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        },
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = true,              // 仅用于公网目标的系统代理竞速与兜底，与浏览器行为对齐
            ConnectTimeout = Timeout.InfiniteTimeSpan,
            PooledConnectionLifetime = TimeSpan.FromSeconds(15)
        })
    {
    }

    internal NetworkProbeService(
        HttpMessageHandler handler,
        HttpMessageHandler? proxyHandler = null,
        Func<Uri, bool>? hasSystemProxy = null)
    {
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan   // 超时由我们自己按预算控制
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProbeUserAgent);

        if (proxyHandler is not null)
        {
            _proxyHttp = new HttpClient(proxyHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _proxyHttp.DefaultRequestHeaders.UserAgent.ParseAdd(ProbeUserAgent);
        }

        _hasSystemProxy = hasSystemProxy ?? HasSystemProxyForUri;
    }

    /// <summary>
    /// 探测目标是否合法。空、超长、不是 IP 也不是域名 → 判为非法。
    /// </summary>
    public static bool IsValidTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        string t = target.Trim();
        if (t.Length > 255) return false;
        if (t.Contains(' ')) return false;
        return true;
    }

    /// <summary>把任意输入规整成可用的探测目标；非法时回落到默认地址。</summary>
    public static string NormalizeTarget(string? target)
    {
        if (!IsValidTarget(target)) return DefaultTarget;
        return target!.Trim();
    }

    /// <summary>把超时秒数钳制到 1–30。</summary>
    public static int NormalizeTimeoutSeconds(int seconds)
        => seconds is < 1 or > 30 ? DefaultTimeoutSeconds : seconds;

    /// <summary>判断目标该走哪种协议：能解析成 IP 就是 ICMP，否则 HTTP。</summary>
    public static ProbeTransport TransportOf(string target)
    {
        string t = (target ?? "").Trim();
        if (t.Contains("://")) return ProbeTransport.Http;

        // 纯 IP 字面量（含 IPv4 / IPv6）
        if (System.Net.IPAddress.TryParse(t, out _)) return ProbeTransport.Icmp;

        // 带端口或路径的也算域名
        return ProbeTransport.Http;
    }

    public Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, CancellationToken ct)
        => ProbeAsync(target, timeout, allowProxyFallback: true, ct);

    public async Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, bool allowProxyFallback, CancellationToken ct)
    {
        string t = NormalizeTarget(target);
        if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

        return TransportOf(t) == ProbeTransport.Icmp
            ? await ProbeIcmpAsync(t, timeout, ct).ConfigureAwait(false)
            : await ProbeHttpAsync(t, timeout, allowProxyFallback, ct).ConfigureAwait(false);
    }

    private async Task<ProbeResult> ProbeIcmpAsync(string target, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(System.Net.IPAddress.Parse(target), timeout,
                Array.Empty<byte>(), null, ct).ConfigureAwait(false);
            sw.Stop();

            return reply.Status switch
            {
                IPStatus.Success => new ProbeResult
                {
                    Success = true,
                    LatencyMs = reply.RoundtripTime,
                    Transport = ProbeTransport.Icmp,
                    Detail = $"出网正常（{reply.RoundtripTime} ms）"
                },
                IPStatus.TimedOut => new ProbeResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Transport = ProbeTransport.Icmp,
                    Detail = $"探测超时（{timeout.TotalSeconds:0.#} 秒无响应）"
                },
                _ => new ProbeResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Transport = ProbeTransport.Icmp,
                    Detail = $"探测失败：{reply.Status}"
                }
            };
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult
            {
                Success = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Transport = ProbeTransport.Icmp,
                Detail = "探测已取消"
            };
        }
        catch (Exception ex)
        {
            return new ProbeResult
            {
                Success = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Transport = ProbeTransport.Icmp,
                Detail = $"探测失败：{ex.Message}"
            };
        }
    }

    private async Task<ProbeResult> ProbeHttpAsync(string target, TimeSpan timeout, bool allowProxyFallback, CancellationToken ct)
    {
        string url = target.Contains("://") ? target : "https://" + target;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length != 0)
        {
            return new ProbeResult { Transport = ProbeTransport.Http, Detail = "探测地址无效" };
        }

        // 公网目标且用户允许系统代理兜底、且当前存在指向该目标的系统代理时：
        // 并发探测直连与系统代理两条路径，任一成功立即返回，与浏览器真实出网路径对齐。
        // 校内域名（*.snnu.edu.cn）与 IP 目标不走代理兜底，避免内网误判。
        if (allowProxyFallback && _proxyHttp is not null && ShouldTryProxyFallback(uri))
        {
            var proxyTimeout = timeout >= TimeSpan.FromSeconds(1) && timeout < ProxyFallbackMinTimeout
                ? ProxyFallbackMinTimeout
                : timeout;

            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var directTask = ProbeHttpWithClientAsync(_http, uri, timeout, raceCts.Token);
            var proxyTask = ProbeHttpWithClientAsync(_proxyHttp, uri, proxyTimeout, raceCts.Token);

            var firstDone = await Task.WhenAny(directTask, proxyTask).ConfigureAwait(false);
            var firstResult = await firstDone.ConfigureAwait(false);
            if (firstResult.Success)
            {
                await raceCts.CancelAsync().ConfigureAwait(false);
                var loser = ReferenceEquals(firstDone, directTask) ? proxyTask : directTask;
                _ = loser.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return ReferenceEquals(firstDone, proxyTask)
                    ? firstResult with { Detail = $"代理 {firstResult.Detail}" }
                    : firstResult;
            }

            if (ct.IsCancellationRequested)
                return firstResult;

            var secondTask = ReferenceEquals(firstDone, directTask) ? proxyTask : directTask;
            var secondResult = await secondTask.ConfigureAwait(false);
            if (secondResult.Success)
            {
                return ReferenceEquals(secondTask, proxyTask)
                    ? secondResult with { Detail = $"代理 {secondResult.Detail}" }
                    : secondResult;
            }

            return ReferenceEquals(firstDone, directTask) ? firstResult : secondResult;
        }

        return await ProbeHttpWithClientAsync(_http, uri, timeout, ct).ConfigureAwait(false);
    }

    private bool ShouldTryProxyFallback(Uri uri)
    {
        if (System.Net.IPAddress.TryParse(uri.IdnHost, out _)) return false;
        if (uri.IdnHost.EndsWith(".snnu.edu.cn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.IdnHost, "snnu.edu.cn", StringComparison.OrdinalIgnoreCase))
            return false;
        return _hasSystemProxy(uri);
    }

    private static bool HasSystemProxyForUri(Uri uri)
        => System.Net.Http.HttpClient.DefaultProxy.GetProxy(uri) is { } proxyUri
           && !Uri.Equals(proxyUri, uri);

    private static bool IsSafeSameSiteHttpsRedirect(Uri original, Uri redirect)
    {
        if (redirect.Scheme != Uri.UriSchemeHttps || redirect.UserInfo.Length != 0)
            return false;

        string a = original.IdnHost;
        string b = redirect.IdnHost;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        // 允许同根域仅差 www. 前缀的 HTTPS 规范化跳转（如 https://baidu.com → https://www.baidu.com）
        static string StripWww(string host)
            => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

        return string.Equals(StripWww(a), StripWww(b), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ProbeResult> ProbeHttpWithClientAsync(
        HttpClient client, Uri uri, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);

        ProbeResult Result(bool success, string detail) => new()
        {
            Success = success,
            LatencyMs = sw.ElapsedMilliseconds,
            Transport = ProbeTransport.Http,
            Detail = $"{uri.Scheme.ToUpperInvariant()} {detail}"
        };

        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead,
                budget.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            // 仅接受同站点（同主机或 www. 规范化）的 HTTPS 跳转；跨主机门户重定向仍判失败。
            if (status is 301 or 302 or 303 or 307 or 308
                && Uri.TryCreate(uri, response.Headers.Location, out var redirect)
                && IsSafeSameSiteHttpsRedirect(uri, redirect))
            {
                uri = redirect;
                using var upgraded = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead,
                    budget.Token).ConfigureAwait(false);
                status = (int)upgraded.StatusCode;
            }

            return status is >= 200 and < 300
                ? Result(true, $"正常（{status} · {sw.ElapsedMilliseconds} ms）")
                : Result(false, $"响应异常（{status}）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(false, "探测已取消");
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return Result(false, $"探测超时（{timeout.TotalSeconds:0.#} 秒无响应）");
        }
        catch (HttpRequestException ex)
        {
            return Result(false, $"连接失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            return Result(false, $"探测失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
        _proxyHttp?.Dispose();
    }
}
