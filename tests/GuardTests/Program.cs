using System.Net;
using System.Net.NetworkInformation;
using SNNUAutoLogin.Services;
using Xunit;

namespace GuardTests;

public sealed class GuardSuiteTests
{
    private static readonly string[] ExpectedMovedUpIds = ["w1", "w3", "w2"];
    private static readonly string[] ExpectedMovedDownIds = ["w3", "w1", "w2"];
    private static readonly string[] ExpectedExportedSsids = ["SNNU-Lab", "SNNU-5G", "SNNU-Dorm"];
    [Fact]
    public async Task Guard_DeviceGuardAndConnectionRules_Pass()
    {
        int checks = 0;
        int failed = 0;

        void Check(bool condition, string name, string detail = "")
        {
            checks++;
            if (condition)
            {
                Console.WriteLine("PASS " + name);
            }
            else
            {
                failed++;
                Console.WriteLine("FAIL " + name + (detail.Length > 0 ? "  → " + detail : ""));
            }
        }

string root = Path.Combine(AppContext.BaseDirectory, "SNNU-GuardTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

try
{
    // ══════════════ 规则校验 ══════════════
    Console.WriteLine("\n规则校验");

    var wired = new ConnectionRule { Id = "w1", MatchType = ConnectionMatchType.Wired, Account = "a", Operator = Operator.Campus };
    var wired2 = new ConnectionRule { Id = "w2", MatchType = ConnectionMatchType.Wired, Account = "b", Operator = Operator.Campus };
    var any = new ConnectionRule { Id = "a1", MatchType = ConnectionMatchType.WirelessAny, Account = "a", Operator = Operator.Campus };
    var any2 = new ConnectionRule { Id = "a2", MatchType = ConnectionMatchType.WirelessAny, Account = "b", Operator = Operator.Campus };
    var ssid1 = new ConnectionRule { Id = "s1", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "校园网", Account = "a", Operator = Operator.Campus };
    var ssid2 = new ConnectionRule { Id = "s2", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "校园网", Account = "b", Operator = Operator.Campus };
    var ssidUpper = new ConnectionRule { Id = "s3", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "校园网", Account = "c", Operator = Operator.Campus };

    Check(ConnectionRuleSet.Validate(wired, new List<ConnectionRule>()) is null, "有线规则合法");
    Check(ConnectionRuleSet.Validate(wired2, new List<ConnectionRule> { wired }) is not null, "有线只能一条");
    Check(ConnectionRuleSet.Validate(any2, new List<ConnectionRule> { any }) is not null, "无线（任意）只能一条");
    Check(ConnectionRuleSet.Validate(ssid2, new List<ConnectionRule> { ssid1 }) is not null, "同一 SSID 不能重复");
    Check(ConnectionRuleSet.Validate(ssidUpper, new List<ConnectionRule> { ssid1 }) is not null, "SSID 重复忽略大小写");
    Check(ConnectionRuleSet.Validate(new ConnectionRule { Id = "x", MatchType = ConnectionMatchType.Wired, Account = "", Operator = Operator.Campus },
        new List<ConnectionRule>()) is not null, "账号为空不合法");
    Check(ConnectionRuleSet.Validate(new ConnectionRule { Id = "x", MatchType = ConnectionMatchType.Wired, Account = "a", Operator = (Operator)99 },
        new List<ConnectionRule>()) is not null, "出口无效不合法");
    Check(ConnectionRuleSet.Validate(new ConnectionRule { Id = "x", MatchType = ConnectionMatchType.WirelessSsid, Account = "a", Operator = Operator.Campus },
        new List<ConnectionRule>()) is not null, "指定 SSID 必须填 SSID");
    Check(ConnectionRuleSet.Validate(new ConnectionRule { Id = "x", MatchType = ConnectionMatchType.WirelessAny, Ssid = "校园网", Account = "a", Operator = Operator.Campus },
        new List<ConnectionRule>()) is not null, "非指定类型不能带 SSID");

    var mixed = ConnectionRuleSet.ValidateSet(new List<ConnectionRule> { wired, wired2, ssid1 }, out var dropped);
    Check(mixed.Count == 2, "非法规则只丢单条，其余保留");
    Check(dropped.Count == 1, "丢弃的规则有说明");

    var dupIdWired = new ConnectionRule { Id = wired.Id, MatchType = ConnectionMatchType.Wired, Account = "dup", Operator = Operator.Campus };
    var dupResult = ConnectionRuleSet.ValidateSet(new List<ConnectionRule> { wired, dupIdWired }, out var dupDropped);
    Check(dupResult.Count == 1 && dupDropped.Count == 1, "重复规则 Id 不得绕过唯一性校验");

    var sorted = ConnectionRuleSet.Sorted(new List<ConnectionRule> { ssid1, any, wired });
    Check(sorted.Count == 3 && sorted[0].MatchType == ConnectionMatchType.Wired
          && sorted[1].MatchType == ConnectionMatchType.WirelessAny
          && sorted[2].MatchType == ConnectionMatchType.WirelessSsid, "排序：有线 → 无线任意 → 无线指定");

    // 空规则集 / 只有无关规则时，绝不能去读 SSID（读 SSID 要敲 WLAN 服务）
    Check(!ConnectionRuleSet.NeedsSsid(null), "空规则指针不需要 SSID");
    Check(!ConnectionRuleSet.NeedsSsid(new List<ConnectionRule>()), "空规则集不需要 SSID");
    Check(!ConnectionRuleSet.NeedsSsid(new List<ConnectionRule> { wired, any }), "只有有线/无线任意时不需要 SSID");
    Check(ConnectionRuleSet.NeedsSsid(new List<ConnectionRule> { wired, any, ssid1 }), "出现指定 SSID 规则时需要 SSID");
    Check(!ConnectionRuleSet.NeedsSsid(new List<ConnectionRule> { new ConnectionRule { Id = "off", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "x", Account = "a", Operator = Operator.Campus, Enabled = false } }),
        "停用的指定 SSID 规则不算需要 SSID");

    // ══════════════ 匹配优先级 ══════════════
    Console.WriteLine("\n匹配优先级");

    var store = new CredentialStore(root);
    store.Load();
    store.Settings.Account = "global-account";
    store.Settings.DefaultPort = 8603;
    store.Save();
    store.SavePassword("global-password");

    var access = new FakeNetworkAccess();
    var resolver = new ConnectionProfileResolver(store, access);

    var ruleWired = new ConnectionRule { Id = "rw", MatchType = ConnectionMatchType.Wired, Account = "wired-acc", Operator = Operator.Campus };
    var ruleAny = new ConnectionRule { Id = "ra", MatchType = ConnectionMatchType.WirelessAny, Account = "any-acc", Operator = Operator.Mobile };
    var ruleSsid = new ConnectionRule { Id = "rs", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "校园网", Account = "ssid-acc", Operator = Operator.Telecom };

    var all = new List<ConnectionRule> { ruleWired, ruleAny, ruleSsid };

    Check(resolver.Match(NetworkAccessKind.Wireless, "校园网", true, all)?.Id == "rs", "指定 SSID 优先于无线任意");
    Check(resolver.Match(NetworkAccessKind.Wireless, "别的网", true, all)?.Id == "ra", "无线任意命中");
    Check(resolver.Match(NetworkAccessKind.Wired, "", false, all)?.Id == "rw", "有线命中");
    Check(resolver.Match(NetworkAccessKind.Wireless, "校园网", false, all)?.Id == "ra", "SSID 不可靠时不命中指定 SSID");
    Check(resolver.Match(NetworkAccessKind.Unknown, "", false, all) is null, "判定不出接入方式时不命中任何规则");

    var disabled = new ConnectionRule { Id = "rd", MatchType = ConnectionMatchType.Wired, Account = "x", Operator = Operator.Campus, Enabled = false };
    Check(resolver.Match(NetworkAccessKind.Wired, "", false, new List<ConnectionRule> { disabled }) is null, "停用的规则不参与匹配");

    // ══════════════ 生效档案 ══════════════
    Console.WriteLine("\n生效档案");

    var empty = resolver.Resolve();
    Check(access.SsidReads == 0, "没有指定 SSID 规则时不读取 SSID");
    Check(empty.IsDefault && empty.Account == "global-account" && empty.Port == 8603, "未命中规则时用全局默认");
    Check(empty.Password == "global-password", "未命中规则时用全局密码");
    Check(empty.Operator == Operator.Mobile, "未命中规则时用全局出口");

    store.Settings.ConnectionRules = new List<ConnectionRule> { ruleSsid };
    store.Save();
    access.Kind = NetworkAccessKind.Wireless;
    access.Ssid = "校园网";
    access.SsidReliable = true;

    var hit = resolver.Resolve(out var matchedAccess);
    Check(matchedAccess is { SsidReliable: true, Ssid: "校园网" } && access.SsidReads == 1,
        "界面得到用于档案判定的那次 SSID 读取结果");
    Check(resolver.Resolve().Rule?.Id == hit.Rule?.Id, "登录和界面解析得到同一条规则");
    Check(!hit.IsDefault && hit.Account == "ssid-acc", "命中规则时用规则的账号");
    Check(hit.Operator == Operator.Telecom, "命中规则时用规则的出口");
    Check(hit.Port == 8603, "命中规则时端口仍是门户分配的那个，不受规则影响");
    Check(hit.Rule?.Id == "rs", "生效档案带上了命中的规则");

    // 规则命中时若该规则没设密码，回落到全局密码
    store.Settings.ConnectionRules = new List<ConnectionRule> { ruleSsid };
    store.Save();
    var noPwd = resolver.Resolve();
    Check(noPwd.Password == "global-password", "规则没设密码时回落到全局密码");

    access.Ssid = "";
    access.SsidReliable = false;
    access.SsidAccessDenied = true;
    var defaultAfterDenial = resolver.Resolve(out var deniedAccess);
    Check(deniedAccess.SsidAccessDenied && defaultAfterDenial.IsDefault,
        "拒绝读取 SSID 时标明失败原因并使用默认档案");

    store.Settings.ConnectionRules = new List<ConnectionRule> { ruleSsid, ruleAny };
    var anyAfterDenial = resolver.Resolve(out deniedAccess);
    Check(deniedAccess.SsidAccessDenied && anyAfterDenial.Rule?.Id == "ra"
        && anyAfterDenial.Operator == Operator.Mobile, "拒绝读取 SSID 时仍可命中无线任意规则");

    store.Settings.ConnectionRules = new List<ConnectionRule>();
    store.Save();

    // ══════════════ 探测目标与协议 ══════════════
    Console.WriteLine("\n探测");

    Check(NetworkProbeService.TransportOf("223.5.5.5") == ProbeTransport.Icmp, "IP 目标走 ICMP");
    Check(NetworkProbeService.TransportOf("example.com") == ProbeTransport.Http, "域名目标走 HTTP");
    Check(NetworkProbeService.TransportOf("http://example.com/x") == ProbeTransport.Http, "网址目标走 HTTP");
    Check(NetworkProbeService.DefaultTarget == "www.snnu.edu.cn", "默认探测目标是学校官网");
    Check(NetworkProbeService.TransportOf(NetworkProbeService.DefaultTarget) == ProbeTransport.Http, "默认目标走 HTTP");
    Check(NetworkProbeService.NormalizeTarget("") == NetworkProbeService.DefaultTarget, "空目标回落默认");
    Check(NetworkProbeService.NormalizeTarget(new string('x', 300)) == NetworkProbeService.DefaultTarget, "超长目标回落默认");
    Check(NetworkProbeService.NormalizeTarget("  1.1.1.1  ") == "1.1.1.1", "目标会去掉首尾空格");
    Check(NetworkProbeService.NormalizeTimeoutSeconds(0) == 3, "超时越界回落默认");
    Check(NetworkProbeService.NormalizeTimeoutSeconds(99) == 3, "超时越界回落默认");
    Check(NetworkProbeService.NormalizeTimeoutSeconds(10) == 10, "合法超时保持不变");

    var handler = new ProbeHttpHandler();
    using var httpProbe = new NetworkProbeService(handler);
    var shortBudget = TimeSpan.FromMilliseconds(100);
    var longBudget = TimeSpan.FromSeconds(5);

    var https = await httpProbe.ProbeAsync("example.test", longBudget, CancellationToken.None);
    Check(https.Success && handler.Requests[^1].Scheme == "https", "裸域名默认使用 HTTPS");

    var upgraded = await httpProbe.ProbeAsync("http://example.test/upgrade", longBudget, CancellationToken.None);
    Check(upgraded.Success && handler.Requests[^2].Scheme == "http" && handler.Requests[^1].Scheme == "https",
        "允许一次同主机 HTTP 到 HTTPS 跳转");

    int beforePortal = handler.Requests.Count;
    var portalRedirect = await httpProbe.ProbeAsync("http://example.test/portal", longBudget, CancellationToken.None);
    Check(!portalRedirect.Success && portalRedirect.Detail.Contains("302") && handler.Requests.Count == beforePortal + 1,
        "跨主机门户跳转判失败");

    var slow = await httpProbe.ProbeAsync("example.test/slow", shortBudget, CancellationToken.None);
    Check(!slow.Success && slow.Detail.Contains("超时"), "短预算使慢响应超时");
    slow = await httpProbe.ProbeAsync("example.test/slow", longBudget, CancellationToken.None);
    Check(slow.Success, "延长预算后慢响应通过");

    using var canceledProbe = new CancellationTokenSource();
    canceledProbe.Cancel();
    var canceled = await httpProbe.ProbeAsync("example.test/slow", longBudget, canceledProbe.Token);
    Check(!canceled.Success && canceled.Detail.Contains("取消"), "主动取消与探测超时分开显示");

    // ══════════════ 守卫状态机 ══════════════
    Console.WriteLine("\n同时在线设备监测");

    int effectivePort = 8605;
    int reauthCalls = 0;
    var portal = new FakePortal();
    var probe = new FakeNetworkProbe { Result = true };

    var guardStore = new CredentialStore(Path.Combine(root, "guard"));
    guardStore.Load();
    guardStore.Settings.DeviceGuardEnabled = false;
    guardStore.Settings.DeviceGuardThreshold = 2;
    guardStore.Settings.DefaultPort = 8605;

    using var guard = new DeviceGuardService(
        guardStore, portal, probe,
        () => effectivePort,
        () => reauthCalls++,
        _ => { });

    Check(guard.Status.State == DeviceGuardState.Disabled, "守卫初始为关闭");

    // 守卫关闭 → 不触发
    portal.DeviceCount = 5;
    await guard.EvaluateAsync();
    Check(probe.Calls == 0, "守卫关闭时不探测");
    Check(portal.DisconnectCalls == 0, "守卫关闭时不断开");

    // 打开守卫
    guardStore.Settings.DeviceGuardEnabled = true;

    // 设备数 2 = 阈值 2 → 不触发
    portal.DeviceCount = 2;
    await guard.EvaluateAsync();
    Check(probe.Calls == 0, "设备数等于阈值时不触发");
    Check(guard.Status.DeviceCount == 2, "卡片显示的设备数正确");

    // 设备数 3 > 阈值 2 → 触发探测，但探测通过 → 不处置
    portal.DeviceCount = 3;
    probe.Result = true;
    await guard.EvaluateAsync();
    Check(probe.Calls == 2, "设备数超过阈值时探测两个目标");
    Check(portal.DisconnectCalls == 0, "探测通过时不处置");

    // 探测失败 → 断开 + 重登
    probe.Result = false;
    portal.DeviceCount = 3;
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 0, "第一轮双失败不断开");
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 0, "第二轮双失败不断开");
    probe.ResultForTarget = target => target == NetworkProbeService.DefaultExternalTarget;
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 0, "仅校外可达也不处置");
    probe.ResultForTarget = null;
    await guard.EvaluateAsync();
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 0, "任一目标恢复后重新计数");
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 1, "第三轮双失败断开本机连接");
    Check(reauthCalls == 1, "探测失败时触发重新认证");
    Check(portal.DisconnectPort == 8605, "断开用的是生效端口");
    Check(guard.Status.State == DeviceGuardState.Cooldown, "处置后进入冷却");

    // 冷却期内不再处置
    await guard.EvaluateAsync();
    Check(portal.DisconnectCalls == 1, "冷却期内不重复处置");

    // 断开失败 → 仍然重登
    portal.DisconnectResult = false;
    await guard.DisposeNowAsync();
    Check(reauthCalls == 2, "断开失败也仍然重新认证");
    Check(guard.Status.State != DeviceGuardState.Stopped, "失败 1 次还不算到上限");

    // 连续失败 3 次 → 停止自动处置
    await guard.DisposeNowAsync();
    Check(guard.Status.State != DeviceGuardState.Stopped, "失败 2 次还不算到上限");
    await guard.DisposeNowAsync();
    Check(guard.Status.State == DeviceGuardState.Stopped, "连续处置失败达上限后停止");
    await guard.ProbeNowAsync();
    Check(guard.Status.State == DeviceGuardState.Stopped, "手动检测不覆盖已停止状态");

    // 设备列表获取失败 → 跳过本轮，不处置
    var guard2 = new DeviceGuardService(
        guardStore, portal, probe, () => 8603, () => { }, _ => { });
    guardStore.Settings.DeviceGuardEnabled = true;
    guardStore.Settings.DeviceGuardThreshold = 2;
    portal.ListSucceeds = false;
    portal.DisconnectCalls = 0;
    probe.Calls = 0;
    await guard2.EvaluateAsync();
    Check(portal.DisconnectCalls == 0, "设备列表获取失败时跳过本轮");
    Check(probe.Calls == 0, "设备列表获取失败时不探测");
    guard2.Dispose();

    var concurrentPortal = new FakePortal { DeviceCount = 3 };
    using var concurrentGuard = new DeviceGuardService(
        guardStore, concurrentPortal, probe, () => effectivePort, () => { }, _ => { });
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    concurrentPortal.BeforeList = () =>
    {
        entered.TrySetResult();
        return release.Task;
    };
    var evaluation = concurrentGuard.EvaluateAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    concurrentGuard.NotifyNetworkChanged();
    concurrentGuard.NotifyNetworkChanged();
    var pending = concurrentGuard.EvaluateAsync();
    Check(concurrentPortal.ListCalls == 1, "换网期间不并发请求设备列表");
    release.SetResult();
    await Task.WhenAll(evaluation, pending).WaitAsync(TimeSpan.FromSeconds(5));
    Check(concurrentPortal.ListCalls == 2, "多次触发只补做一次评估");
    Check(concurrentPortal.DisconnectCalls == 0, "换网后旧结果不计入连续失败");
    await concurrentGuard.EvaluateAsync();
    Check(concurrentPortal.DisconnectCalls == 0, "新网络第二轮失败不处置");
    await concurrentGuard.EvaluateAsync();
    Check(concurrentPortal.DisconnectCalls == 1, "新网络第三轮失败只处置一次");

    var oldPort = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var discovery = new PortalPortDiscovery(_ => oldPort.Task);
    var discovering = discovery.DiscoverAsync();
    discovery.Invalidate();
    oldPort.SetResult(8605);
    Check(await discovering is null && discovery.CurrentPort is null, "换网后的旧端口响应被丢弃");

    // ══════════════ 接入方式判定（真实网卡） ══════════════
    Console.WriteLine("\n接入方式判定");

    var candidates = NetworkAccessService.PhysicalCandidates();
    bool allPhysical = candidates.All(c =>
        c.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211);
    Check(allPhysical, "候选网卡里没有虚拟隧道/蓝牙/回环", string.Join(", ", candidates.Select(c => c.Description)));

    var index = NetworkAccessService.BestInterfaceIndex(System.Net.IPAddress.Parse("223.5.5.5"));
    Check(index is null || index.Value > 0, "GetBestInterfaceEx 用 16 字节 sockaddr 不会报错");

    var (ssid, reliable, accessDenied) = NetworkAccessService.ReadSsid(null);
    Check(ssid.Length == 0 && !reliable && !accessDenied, "网卡标识为空时降级为取不到 SSID");

    // 真实布局：isState(4) | mode(4) | profileName[256]WCHAR(512) | DOT11_SSID
    // 所以 uSSIDLength 在偏移 520，SSID 字节从 524 开始。
    var fake = new byte[560];
    fake[520] = 3;                      // uSSIDLength = 3
    fake[524] = (byte)'a';
    fake[525] = (byte)'b';
    fake[526] = (byte)'c';
    var (parsed, parsedOk) = NetworkAccessService.ParseSsid(fake);
    Check(parsedOk && parsed == "abc", "SSID 缓冲按规范偏移（520）解析");

    var utf8Buf = new byte[560];
    var utf8Bytes = System.Text.Encoding.UTF8.GetBytes("校园网");
    utf8Buf[520] = (byte)utf8Bytes.Length;
    Array.Copy(utf8Bytes, 0, utf8Buf, 524, utf8Bytes.Length);
    var (utf8Ssid, utf8Ok) = NetworkAccessService.ParseSsid(utf8Buf);
    Check(utf8Ok && utf8Ssid == "校园网", "规范偏移支持 UTF-8 中文 SSID");

    // 偏移 8 是 profileName 的头（UTF-16 的 'm' = 0x6D），不是 SSID 长度。
    // 以前把它当长度读会得到 109，才导致「永远取不到 SSID」。
    var wrongOffset = new byte[560];
    wrongOffset[8] = (byte)'m';         // 0x6D
    wrongOffset[9] = 0x00;
    var (_, wrongOk) = NetworkAccessService.ParseSsid(wrongOffset);
    Check(!wrongOk, "偏移 8 的 profileName 不会被误当成 SSID 长度");

    // 真实机型取到的形态：profileName 是 UTF-16，SSID 在 520
    var real = new byte[604];
    var profileName = System.Text.Encoding.Unicode.GetBytes("mtt_315_5G");
    Array.Copy(profileName, 0, real, 8, profileName.Length);
    real[520] = 10;
    var realBytes = System.Text.Encoding.ASCII.GetBytes("mtt_315_5G");
    Array.Copy(realBytes, 0, real, 524, realBytes.Length);
    var (realSsid, realOk) = NetworkAccessService.ParseSsid(real);
    Check(realOk && realSsid == "mtt_315_5G", "实机形态的连接属性能解出 SSID");

    var garbage = new byte[560];
    garbage[520] = 200;                 // 长度不合法
    var (_, garbageOk) = NetworkAccessService.ParseSsid(garbage);
    Check(!garbageOk, "非法 SSID 长度被拒绝");

    // 兜底扫描：SSID 落在非规范位置时仍要能解出来
    var offSpec = new byte[560];
    offSpec[300] = 4;
    offSpec[304] = (byte)'t';
    offSpec[305] = (byte)'e';
    offSpec[306] = (byte)'s';
    offSpec[307] = (byte)'t';
    var (fallback, fallbackOk) = NetworkAccessService.ParseSsid(offSpec);
    Check(fallbackOk && fallback == "test", "非规范偏移时兜底扫描能解出 SSID");

    // ══════════════ 连接规则复制粘贴同步 ══════════════
    Console.WriteLine("\n连接规则同步");

    var syncSource = new List<ConnectionRule>
    {
        new() { Id = "r-wired", MatchType = ConnectionMatchType.Wired, Account = "20240001", Operator = Operator.Campus, Enabled = true },
        new() { Id = "r-ssid", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "SNNU-Dorm", Account = "20240002", Operator = Operator.Mobile, Enabled = false }
    };
    var syncPasswords = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["r-wired"] = "pwd-wired",
        ["r-ssid"] = "pwd-ssid"
    };

    string exportedWithPwd = ConnectionRuleSync.Export(syncSource, k => syncPasswords.GetValueOrDefault(k, ""), includePasswords: true);
    Check(exportedWithPwd.StartsWith(ConnectionRuleSync.Prefix, StringComparison.Ordinal), "导出的规则文本带版本前缀");

    string wrappedWithWhitespace = exportedWithPwd[..24] + "\r\n  " + exportedWithPwd[24..] + "  \n";
    var parsedWithPwd = ConnectionRuleSync.Parse(wrappedWithWhitespace);
    Check(parsedWithPwd.Success && parsedWithPwd.Entries.Count == 2
        && parsedWithPwd.Entries[0].Rule.MatchType == ConnectionMatchType.Wired
        && parsedWithPwd.Entries[0].Password == "pwd-wired"
        && parsedWithPwd.Entries[1].Rule.Ssid == "SNNU-Dorm"
        && parsedWithPwd.Entries[1].Rule.Enabled == false
        && parsedWithPwd.Entries[1].Password == "pwd-ssid",
        "带换行和空格的规则文本往返解析保留全部字段与密码");

    string exportedNoPwd = ConnectionRuleSync.Export(syncSource, k => syncPasswords.GetValueOrDefault(k, ""), includePasswords: false);
    var parsedNoPwd = ConnectionRuleSync.Parse(exportedNoPwd);
    Check(parsedNoPwd.Success && parsedNoPwd.Entries.All(e => e.Password is null), "不含密码导出时不会泄露密码");

    var parsedRawJson = ConnectionRuleSync.Parse("{\"version\":1,\"rules\":[{\"matchType\":\"WirelessAny\",\"account\":\"20240003\",\"operator\":\"Telecom\"}]}");
    Check(parsedRawJson.Success && parsedRawJson.Entries.Count == 1
        && parsedRawJson.Entries[0].Rule.MatchType == ConnectionMatchType.WirelessAny
        && parsedRawJson.Entries[0].Rule.Operator == Operator.Telecom
        && parsedRawJson.Entries[0].Rule.Enabled,
        "支持直接粘贴原始 JSON 并默认启用");

    Check(!ConnectionRuleSync.Parse("BAD-PREFIX:abc").Success, "非法前缀被拒绝");
    Check(!ConnectionRuleSync.Parse(ConnectionRuleSync.Prefix + "!!!invalid-base64!!!").Success, "损坏 Base64 被拒绝");
    Check(!ConnectionRuleSync.Parse("{\"version\":99,\"rules\":[]}").Success, "不支持的规则版本被拒绝");
    Check(!ConnectionRuleSync.Parse("{\"version\":1,\"rules\":[]}").Success, "空规则列表被拒绝");

    var localExisting = new List<ConnectionRule>
    {
        new() { Id = "local-wired", MatchType = ConnectionMatchType.Wired, Account = "old-acc", Operator = Operator.Unicom, Enabled = true, PasswordRef = "ref-wired" },
        new() { Id = "local-any", MatchType = ConnectionMatchType.WirelessAny, Account = "keep-me", Operator = Operator.Mobile, Enabled = true }
    };

    var mergeNoPwd = ConnectionRuleSync.Merge(localExisting, parsedNoPwd.Entries, RuleSyncMode.Merge);
    Check(mergeNoPwd.AddedCount == 1 && mergeNoPwd.UpdatedCount == 1 && mergeNoPwd.Rules.Count == 3, "合并模式更新命中规则、保留其余本机规则并新增缺失规则");
    var mergedWired = mergeNoPwd.Rules.Single(r => r.MatchType == ConnectionMatchType.Wired);
    Check(mergedWired.Id == "local-wired" && mergedWired.CredentialKey == "ref-wired"
        && mergedWired.Account == "20240001" && mergedWired.Operator == Operator.Campus
        && mergeNoPwd.PasswordsToSave.Count == 0,
        "无密码同步合并时保留本机原规则 ID 与原密码索引");

    var mergeWithPwd = ConnectionRuleSync.Merge(localExisting, parsedWithPwd.Entries, RuleSyncMode.Merge);
    Check(mergeWithPwd.PasswordsToSave.TryGetValue("ref-wired", out var savedRefPwd) && savedRefPwd == "pwd-wired"
        && mergeWithPwd.PasswordsToSave.Count == 2,
        "含密码同步合并时把新密码写入原凭据键");

    var replaceRes = ConnectionRuleSync.Merge(localExisting, parsedWithPwd.Entries, RuleSyncMode.Replace);
    Check(replaceRes.Rules.Count == 2 && replaceRes.AddedCount == 2
        && replaceRes.CredentialKeysToDelete.Contains("ref-wired")
        && replaceRes.CredentialKeysToDelete.Contains("local-any"),
        "覆盖模式替换所有规则并返回待清理旧凭据键");

    // ══════════════ 规则调序与 Wi-Fi 自动选网 ══════════════
    Console.WriteLine("\n规则调序与 Wi-Fi 自动选网");

    var w1 = new ConnectionRule { Id = "w1", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "SNNU-5G", Account = "a1", Operator = Operator.Campus, Enabled = true };
    var w2 = new ConnectionRule { Id = "w2", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "SNNU-Dorm", Account = "a2", Operator = Operator.Mobile, Enabled = true };
    var w3 = new ConnectionRule { Id = "w3", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "SNNU-Lab", Account = "a3", Operator = Operator.Unicom, Enabled = true };
    var movedUp = ConnectionRuleSet.Move(new List<ConnectionRule> { w1, w2, w3 }, "w3", -1);
    Check(movedUp.Select(r => r.Id).SequenceEqual(ExpectedMovedUpIds), "规则上移一位后顺序正确");
    var movedClamped = ConnectionRuleSet.Move(movedUp, "w1", -1);
    Check(movedClamped.Select(r => r.Id).SequenceEqual(ExpectedMovedUpIds), "首条规则上移不会越界");
    var movedDown = ConnectionRuleSet.Move(movedUp, "w1", +1);
    Check(movedDown.Select(r => r.Id).SequenceEqual(ExpectedMovedDownIds), "规则下移一位后顺序正确");

    string orderedExport = ConnectionRuleSync.Export(movedDown, includePasswords: false);
    var parsedOrdered = ConnectionRuleSync.Parse(orderedExport);
    Check(parsedOrdered.Success
        && parsedOrdered.Entries.Select(e => e.Rule.Ssid).SequenceEqual(ExpectedExportedSsids),
        "复制同步导出保留用户设定的规则顺序");

    var ifGuid = Guid.NewGuid();
    var scanned = new List<AvailableWifiNetwork>
    {
        new(ifGuid, "SNNU-Dorm", "SNNU-Dorm", HasProfile: true, IsConnected: false, Connectable: true, IsOpenNetwork: false, SignalQuality: 90),
        new(ifGuid, "SNNU-5G", "SNNU-5G", HasProfile: true, IsConnected: false, Connectable: true, IsOpenNetwork: false, SignalQuality: 70),
        new(ifGuid, "Random-Cafe", "Random-Cafe", HasProfile: true, IsConnected: false, Connectable: true, IsOpenNetwork: false, SignalQuality: 99)
    };
    var priorityRules = new List<ConnectionRule> { w1, w2, w3 }; // 5G > Dorm > Lab

    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Unknown, "", false, priorityRules, scanned)?.Rule.Ssid == "SNNU-5G",
        "未连接时按规则顺序优先选择排在前面的 SSID（忽略信号更强的低优先级）");
    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Wired, "", false, priorityRules, scanned) is null,
        "有线接入时不切换 Wi-Fi");
    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Wireless, "My-Hotspot", true, priorityRules, scanned) is null,
        "连着非规则内的无线网络时不强行切走");
    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Wireless, "SNNU-Dorm", true, priorityRules, scanned)?.Rule.Ssid == "SNNU-5G",
        "当前在低优先级规则 Wi-Fi 且高优先级可用时自动切向高优先级");
    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Wireless, "SNNU-5G", true, priorityRules, scanned) is null,
        "已在最高优先级可用规则 Wi-Fi 上时不重复连接");
    Check(WifiAutoConnectPlanner.SelectTarget(NetworkAccessKind.Unknown, "", false, priorityRules, scanned,
        ssid => string.Equals(ssid, "SNNU-5G", StringComparison.OrdinalIgnoreCase))?.Rule.Ssid == "SNNU-Dorm",
        "高优先级 SSID 处于冷却期时自动顺延尝试下一条可用规则");

    // ══════════════ 物理网卡过滤 ══════════════
    Console.WriteLine("\n物理网卡过滤");

    Check(PhysicalNetworkSelector.IsVirtualAdapterDescription("Clash TUN Adapter"), "识别 Clash TUN 虚拟网卡");
    Check(PhysicalNetworkSelector.IsVirtualAdapterDescription("WireGuard Tunnel"), "识别 WireGuard 虚拟网卡");
    Check(PhysicalNetworkSelector.IsVirtualAdapterDescription("Hyper-V Virtual Ethernet Adapter"), "识别 Hyper-V 虚拟网卡");
    Check(!PhysicalNetworkSelector.IsVirtualAdapterDescription("Intel(R) Wi-Fi 6 AX201 160MHz"), "放行物理无线网卡");
    Check(!PhysicalNetworkSelector.IsVirtualAdapterDescription("Realtek PCIe GbE Family Controller"), "放行物理有线网卡");
    Check(!PhysicalNetworkSelector.IsPhysicalCandidate(NetworkInterfaceType.Tunnel, OperationalStatus.Up, "Wintun", true, true),
        "Tunnel 类型网卡不作为物理网卡候选");
    Check(PhysicalNetworkSelector.IsPhysicalCandidate(NetworkInterfaceType.Ethernet, OperationalStatus.Up, "Realtek PCIe GbE", true, true),
        "正常物理有线网卡通过筛选");
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}

Console.WriteLine(failed == 0 ? $"\n全部通过（{checks} 项）" : $"\n{failed} 项失败（共 {checks} 项）");
Assert.Equal(0, failed);
    }
}

sealed class ProbeHttpHandler : HttpMessageHandler
{
    public List<Uri> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Requests.Add(uri);
        if (uri.AbsolutePath == "/slow")
            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);

        if (uri.AbsolutePath == "/portal" || (uri.AbsolutePath == "/upgrade" && uri.Scheme == "http"))
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(uri.AbsolutePath == "/portal"
                ? "https://portal.test/login" : "https://example.test/upgrade");
            return redirect;
        }

        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

