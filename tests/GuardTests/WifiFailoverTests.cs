using System.Net;
using System.Net.Http;
using SNNUAutoLogin.Services;
using Xunit;

namespace GuardTests;

public sealed class WifiFailoverTests
{
    private static readonly string[] ExpectedSwitchB = ["SNNU-B"];
    private static readonly string[] ExpectedSwitchBThenC = ["SNNU-B", "SNNU-C"];

    private sealed class MemoryCredentialSource : ICredentialSource
    {
        public AppSettings Settings { get; set; } = new();
        public bool HasPassword => true;
        public string LoadPassword() => "secret";
        public string LoadRulePassword(string key) => "rule-secret";
    }

    private sealed class FakeWifiSwitcher : IWifiSwitcher
    {
        public bool Supported { get; set; } = true;
        public NetworkAccessInfo Access { get; set; } = new()
        {
            Kind = NetworkAccessKind.Wireless,
            Ssid = "SNNU-A",
            SsidReliable = true
        };
        public IReadOnlyList<AvailableWifiNetwork> Available { get; set; } = Array.Empty<AvailableWifiNetwork>();
        public Func<AvailableWifiNetwork, bool>? OnConnect { get; set; }
        public List<string> ConnectAttempts { get; } = new();
        public int ScanCalls { get; private set; }
        public Action? OnScan { get; set; }

        public Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct)
        {
            ScanCalls++;
            OnScan?.Invoke();
            return Task.FromResult(Available);
        }

        public Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct)
        {
            ConnectAttempts.Add(network.Ssid);
            bool ok = OnConnect?.Invoke(network) ?? true;
            if (ok)
            {
                Access = new NetworkAccessInfo
                {
                    Kind = NetworkAccessKind.Wireless,
                    Ssid = network.Ssid,
                    SsidReliable = true
                };
            }
            return Task.FromResult(ok);
        }

        public NetworkAccessInfo CurrentAccess() => Access;
    }

    /// <summary>
    /// 轻量级可推进时钟：让 Task.Delay(..., timeProvider, ct) 立即完成，避免测试真实等待数十秒。
    /// </summary>
    private sealed class FastForwardTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 27, 12, 0, 0, TimeSpan.FromHours(8));
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");

        public void Advance(TimeSpan delta) => _now += delta;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _now += dueTime > TimeSpan.Zero ? dueTime : TimeSpan.Zero;
                callback(state);
            }
            return new NoopTimer();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static ConnectionRule SsidRule(string id, string ssid, bool enabled = true) => new()
    {
        Id = id,
        MatchType = ConnectionMatchType.WirelessSsid,
        Ssid = ssid,
        Account = "20240001",
        Operator = Operator.Mobile,
        Enabled = enabled
    };

    private static AvailableWifiNetwork Net(string ssid, bool hasProfile = true, bool isConnected = false,
        bool connectable = true, bool isOpen = false, uint signal = 70)
        => new(Guid.NewGuid(), ssid, hasProfile ? ssid : "", hasProfile, isConnected, connectable, isOpen, signal);

    [Fact]
    public void Planner_SelectsNextInRuleOrder_SkippingCurrentAndTried()
    {
        var rules = new List<ConnectionRule>
        {
            SsidRule("r1", "SNNU-A"),
            SsidRule("r2", "SNNU-B"),
            SsidRule("r3", "SNNU-C")
        };
        var available = new List<AvailableWifiNetwork>
        {
            Net("SNNU-A", isConnected: true, signal: 95),
            Net("SNNU-B", signal: 40),
            Net("SNNU-C", signal: 90)
        };

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SNNU-A" };
        Assert.Equal("SNNU-B", WifiFailoverPlanner.SelectNext("SNNU-A", rules, available, tried)?.Rule.Ssid);

        tried.Add("SNNU-B");
        Assert.Equal("SNNU-C", WifiFailoverPlanner.SelectNext("SNNU-B", rules, available, tried)?.Rule.Ssid);

        tried.Add("SNNU-C");
        Assert.Null(WifiFailoverPlanner.SelectNext("SNNU-C", rules, available, tried));
    }

    [Fact]
    public void Planner_RespectsEdgeCases()
    {
        var rules = new List<ConnectionRule>
        {
            new() { Id = "w0", MatchType = ConnectionMatchType.Wired, Account = "a", Enabled = true },
            SsidRule("r1", "SNNU-A"),
            SsidRule("r2", "SNNU-Disabled", enabled: false),
            SsidRule("r3", "SNNU-B"),
            SsidRule("r4", "SNNU-C")
        };
        var available = new List<AvailableWifiNetwork>
        {
            Net("SNNU-A", isConnected: true),
            Net("SNNU-Disabled"),
            Net("SNNU-B", hasProfile: false, isOpen: false), // 加密且无 profile -> 跳过
            Net("SNNU-C", hasProfile: false, isOpen: true, signal: 30),
            Net("SNNU-C", hasProfile: true, isOpen: false, signal: 10),
            Net("SNNU-C", hasProfile: true, isOpen: false, signal: 50)
        };

        Assert.Equal(3, WifiFailoverPlanner.CountEligibleRules(rules));
        Assert.True(WifiFailoverPlanner.HasRuleForSsid(rules, "snnu-b"));
        Assert.False(WifiFailoverPlanner.HasRuleForSsid(rules, "My-Hotspot"));

        // 当前连着非规则热点 -> 不切换
        Assert.Null(WifiFailoverPlanner.SelectNext("My-Hotspot", rules, available, null));

        // 跳过禁用与无凭据规则，同名 BSS 选有 profile 且信号最强者
        var picked = WifiFailoverPlanner.SelectNext("SNNU-A", rules, available, null);
        Assert.NotNull(picked);
        Assert.Equal("SNNU-C", picked!.Rule.Ssid);
        Assert.True(picked.Network.HasProfile);
        Assert.Equal(50u, picked.Network.SignalQuality);

        // 少于 2 条启用 SSID 规则 -> null
        Assert.Null(WifiFailoverPlanner.SelectNext("SNNU-A", new[] { SsidRule("r1", "SNNU-A") }, available, null));
    }

    [Fact]
    public async Task Service_TriggersOnlyAfterNRounds_UsingExternalProbeOnly()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 3,
                DeviceGuardProbeTarget = "internal.test",
                DeviceGuardExternalProbeTarget = "external.test",
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };

        var probe = new FakeNetworkProbe
        {
            // 校内通、校外不通 -> 按用户选择（只看外网探测目标），仍应计入失败
            ResultForTarget = target => target == "internal.test"
        };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork>
            {
                Net("SNNU-A", isConnected: true),
                Net("SNNU-B")
            },
            OnConnect = net =>
            {
                // 切到 B 后外网恢复
                probe.ResultForTarget = _ => true;
                return true;
            }
        };
        var time = new FastForwardTimeProvider();
        int targetConnectedCalls = 0;

        await using var service = new WifiFailoverService(
            store, probe, switcher, () => targetConnectedCalls++, timeProvider: time);

        await service.EvaluateAsync();
        Assert.Equal(1, service.Status.FailedRounds);
        Assert.Empty(switcher.ConnectAttempts);

        await service.EvaluateAsync();
        Assert.Equal(2, service.Status.FailedRounds);
        Assert.Empty(switcher.ConnectAttempts);

        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Recovered, service.Status.State);
        Assert.Equal(ExpectedSwitchB, switcher.ConnectAttempts);
        Assert.Equal("SNNU-B", service.Status.CurrentTargetSsid);
        Assert.Equal(1, targetConnectedCalls);

        // 故障 SSID A 持续抑制：即使下一轮探测已转为 Watching 且同 Wi-Fi (SNNU-B) 内发生 IP/路由抖动，也不应清空抑制
        Assert.True(service.IsSuppressed("SNNU-A"));
        time.Advance(TimeSpan.FromMinutes(2));
        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Watching, service.Status.State);
        Assert.True(service.IsSuppressed("SNNU-A"));
        service.NotifyExternalNetworkChanged();
        Assert.True(service.IsSuppressed("SNNU-A"));

        // 用户手动切换到其他网络后才解除故障抑制
        switcher.Access = new NetworkAccessInfo { Kind = NetworkAccessKind.Wired };
        service.NotifyExternalNetworkChanged();
        Assert.False(service.IsSuppressed("SNNU-A"));
    }

    [Fact]
    public async Task EnginePauseAndLeaseBlockAutomaticNetworkChange()
    {
        var store = new MemoryCredentialSource();
        var time = new FastForwardTimeProvider();
        await using var engine = new AutoLoginEngine(store, new FakeNetworkAccess(), EventDispatcher.Inline, timeProvider: time);
        engine.SetPeriodicPaused(true);
        Assert.True(engine.Coordinator.PeriodicPaused);
        Assert.True(engine.Guard.PeriodicPaused);
        Assert.True(engine.Failover.PeriodicPaused);
        Assert.Null(engine.TryBeginAutomaticNetworkChange());
        engine.SetPeriodicPaused(false);
        store.Settings.RecoveryPauseUntilUnixSeconds = time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        Assert.Null(engine.TryBeginAutomaticNetworkChange());
        store.Settings.RecoveryPauseUntilUnixSeconds = 0;
        using (var lease = engine.TryBeginAutomaticNetworkChange())
        {
            Assert.NotNull(lease);
            Assert.Null(engine.TryBeginAutomaticNetworkChange());
        }
        using var next = engine.TryBeginAutomaticNetworkChange();
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_PauseDuringScanOrSwitchDoesNotStartAnotherSwitch(bool pauseDuringScan)
    {
        var time = new FastForwardTimeProvider();
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                ConnectionRules = new List<ConnectionRule> { SsidRule("r1", "SNNU-A"), SsidRule("r2", "SNNU-B"), SsidRule("r3", "SNNU-C") }
            }
        };
        void Pause() => store.Settings.RecoveryPauseUntilUnixSeconds = time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B"), Net("SNNU-C") },
            OnScan = pauseDuringScan ? Pause : null,
            OnConnect = _ => { Pause(); return true; }
        };
        int notified = 0;
        await using var service = new WifiFailoverService(store, new FakeNetworkProbe { Result = false },
            switcher, () => notified++, timeProvider: time);
        await service.EvaluateAsync();
        await service.EvaluateAsync();
        if (pauseDuringScan)
        {
            Assert.Empty(switcher.ConnectAttempts);
            Assert.Equal(0, notified);
        }
        else
        {
            Assert.Equal(ExpectedSwitchB, switcher.ConnectAttempts);
            Assert.Equal(1, notified);
        }
    }

    [Fact]
    public async Task Service_SkipsDuplicateRelogin_WhenGuardRecentlyReauthenticated()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };
        var probe = new FakeNetworkProbe { Result = false };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B") },
            OnConnect = _ =>
            {
                probe.Result = true;
                return true;
            }
        };
        int recoverCalls = 0;

        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            recoverCurrentWifi: _ => { recoverCalls++; return Task.FromResult(true); },
            recentlyReauthenticated: () => true,
            timeProvider: new FastForwardTimeProvider());

        await service.EvaluateAsync();
        await service.EvaluateAsync();

        Assert.Equal(0, recoverCalls);
        Assert.Equal(ExpectedSwitchB, switcher.ConnectAttempts);
        Assert.Equal(WifiFailoverState.Recovered, service.Status.State);
    }

    [Fact]
    public async Task Service_RecoversOnCurrentWifiFirst_WithoutSwitching()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };
        var probe = new FakeNetworkProbe { Result = false };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B") }
        };
        int recoverCalls = 0;

        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            recoverCurrentWifi: _ =>
            {
                recoverCalls++;
                // 重新登录后当前 Wi-Fi 恢复外网
                probe.Result = true;
                return Task.FromResult(true);
            },
            timeProvider: new FastForwardTimeProvider());

        await service.EvaluateAsync();
        Assert.Equal(0, recoverCalls);

        await service.EvaluateAsync();
        Assert.Equal(1, recoverCalls);
        Assert.Empty(switcher.ConnectAttempts);
        Assert.Equal(WifiFailoverState.Watching, service.Status.State);
        Assert.False(service.IsSuppressed("SNNU-A"));
    }

    [Fact]
    public async Task Service_FallsThroughBToC_AndCooldownWhenAllFail()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                WifiFailoverCooldownMinutes = 5,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B"),
                    SsidRule("r3", "SNNU-C")
                }
            }
        };
        var probe = new FakeNetworkProbe { Result = false };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork>
            {
                Net("SNNU-A", isConnected: true),
                Net("SNNU-B"),
                Net("SNNU-C")
            }
        };
        var time = new FastForwardTimeProvider();

        int recoverCalls = 0;
        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            recoverCurrentWifi: _ =>
            {
                recoverCalls++;
                return Task.FromResult(true);
            },
            timeProvider: time);

        await service.EvaluateAsync();
        await service.EvaluateAsync();

        Assert.Equal(1, recoverCalls);
        Assert.Equal(WifiFailoverState.Cooldown, service.Status.State);
        Assert.Equal(ExpectedSwitchBThenC, switcher.ConnectAttempts);
        Assert.True(service.IsSuppressed("SNNU-A"));
        Assert.True(service.IsSuppressed("SNNU-B"));
        Assert.True(service.IsSuppressed("SNNU-C"));

        // 5 分钟冷却期内不再尝试切换
        time.Advance(TimeSpan.FromMinutes(4));
        await service.EvaluateAsync();
        Assert.Equal(2, switcher.ConnectAttempts.Count);

        // 冷却结束后重新进入监视并重试新一圈
        time.Advance(TimeSpan.FromMinutes(2));
        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Watching, service.Status.State);
        Assert.Equal(1, service.Status.FailedRounds);

        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Cooldown, service.Status.State);
        Assert.True(switcher.ConnectAttempts.Count > 2);
    }

    [Fact]
    public async Task Service_SkipsWhenDisabledPausedBusyOrWired()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = false,
                WifiFailoverRounds = 2,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };
        var probe = new FakeNetworkProbe { Result = false };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B") }
        };
        bool busy = false;
        bool captcha = false;
        bool guardDisposing = false;

        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            shouldSkipRound: () => guardDisposing,
            isAuthenticating: () => busy,
            hasPendingCaptcha: () => captcha,
            timeProvider: new FastForwardTimeProvider());

        // 开关关闭
        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Disabled, service.Status.State);
        Assert.Equal(0, probe.Calls);

        store.Settings.WifiFailoverEnabled = true;

        // 认证中
        busy = true;
        await service.EvaluateAsync();
        Assert.Equal(0, service.Status.FailedRounds);
        busy = false;

        // 验证码待输入
        captcha = true;
        await service.EvaluateAsync();
        Assert.Equal(0, service.Status.FailedRounds);
        captcha = false;

        // 守卫处置中
        guardDisposing = true;
        await service.EvaluateAsync();
        Assert.Equal(0, service.Status.FailedRounds);
        guardDisposing = false;

        // 锁屏暂停
        service.PeriodicPaused = true;
        await service.EvaluateAsync();
        Assert.Equal(0, service.Status.FailedRounds);
        service.PeriodicPaused = false;

        // 有线接入
        switcher.Access = new NetworkAccessInfo { Kind = NetworkAccessKind.Wired };
        await service.EvaluateAsync();
        Assert.Equal(0, service.Status.FailedRounds);
        Assert.Equal(0, probe.Calls);

        // 平台不支持
        switcher.Supported = false;
        await service.EvaluateAsync();
        Assert.Equal(WifiFailoverState.Disabled, service.Status.State);
    }

    [Fact]
    public void Settings_CloneAndNormalizeFailoverFields()
    {
        var original = new AppSettings
        {
            WifiFailoverEnabled = true,
            WifiFailoverRounds = 5,
            WifiFailoverCooldownMinutes = 15,
            WifiFailoverSettleTimeoutSeconds = 60,
            WifiFailoverKeepFallback = false,
            DeviceGuardFallbackExternalProbeTargets = "https://a.test/204, https://b.test/204",
            DeviceGuardProbeUseProxyFallback = false
        };
        var cloned = original.Clone();
        Assert.True(cloned.WifiFailoverEnabled);
        Assert.Equal(5, cloned.WifiFailoverRounds);
        Assert.Equal(15, cloned.WifiFailoverCooldownMinutes);
        Assert.Equal(60, cloned.WifiFailoverSettleTimeoutSeconds);
        Assert.False(cloned.WifiFailoverKeepFallback);
        Assert.Equal("https://a.test/204, https://b.test/204", cloned.DeviceGuardFallbackExternalProbeTargets);
        Assert.False(cloned.DeviceGuardProbeUseProxyFallback);

        Assert.Equal(45, WifiFailoverService.NormalizeSettleTimeoutSeconds(5));
        Assert.Equal(15, WifiFailoverService.NormalizeSettleTimeoutSeconds(15));
        Assert.Equal(120, WifiFailoverService.NormalizeSettleTimeoutSeconds(120));
        Assert.Equal(45, WifiFailoverService.NormalizeSettleTimeoutSeconds(300));
        Assert.Equal("https://a.test/204, https://b.test/204",
            NetworkProbeService.NormalizeTargetList(" https://a.test/204 ; https://b.test/204\nhttps://a.test/204 "));
        Assert.Equal("", NetworkProbeService.NormalizeTargetList("   "));

        Assert.Equal(3, WifiFailoverService.NormalizeRounds(0));
        Assert.Equal(3, WifiFailoverService.NormalizeRounds(1));
        Assert.Equal(2, WifiFailoverService.NormalizeRounds(2));
        Assert.Equal(10, WifiFailoverService.NormalizeRounds(10));
        Assert.Equal(3, WifiFailoverService.NormalizeRounds(99));

        Assert.Equal(10, WifiFailoverService.NormalizeCooldownMinutes(0));
        Assert.Equal(1, WifiFailoverService.NormalizeCooldownMinutes(1));
        Assert.Equal(60, WifiFailoverService.NormalizeCooldownMinutes(60));
        Assert.Equal(10, WifiFailoverService.NormalizeCooldownMinutes(120));
    }

    [Fact]
    public async Task ExternalProbe_SucceedsWhenPrimaryFailsButFallback204Succeeds()
    {
        var probe = new FakeNetworkProbe
        {
            ResultForTarget = target => target == NetworkProbeService.FallbackExternalTargets[0]
        };

        var result = await DeviceGuardService.ProbeExternalWithFallbackAsync(
            probe, "www.baidu.com", TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("备用检测通过", result.Detail);

        // 用户清空备用外网地址时，不再发起备用补测
        var noFallback = await DeviceGuardService.ProbeExternalWithFallbackAsync(
            probe, "www.baidu.com", TimeSpan.FromSeconds(3), CancellationToken.None, fallbackTargetsRaw: "");
        Assert.False(noFallback.Success);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    [Fact]
    public async Task NetworkProbe_AllowsSameSiteHttpsRedirect_ButRejectsPortalRedirect()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri?.Host == "example.test")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redirect.Headers.Location = new Uri("https://www.example.test/");
                return redirect;
            }
            if (req.RequestUri?.Host == "www.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (req.RequestUri?.Host == "hijacked.test")
            {
                var portal = new HttpResponseMessage(HttpStatusCode.Found);
                portal.Headers.Location = new Uri("http://202.117.144.205/eportal/index.jsp");
                return portal;
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        using var probe = new NetworkProbeService(handler);
        var ok = await probe.ProbeAsync("https://example.test", TimeSpan.FromSeconds(3), allowProxyFallback: false, CancellationToken.None);
        Assert.True(ok.Success);

        var hijacked = await probe.ProbeAsync("https://hijacked.test", TimeSpan.FromSeconds(3), allowProxyFallback: false, CancellationToken.None);
        Assert.False(hijacked.Success);
    }

    [Fact]
    public async Task Service_SwitchesImmediately_WhenStage1RecoverCannotRun()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };
        var probe = new FakeNetworkProbe { Result = false };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B") },
            OnConnect = _ =>
            {
                probe.Result = true;
                return true;
            }
        };
        int recoverCalls = 0;

        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            recoverCurrentWifi: _ => { recoverCalls++; return Task.FromResult(false); },
            timeProvider: new FastForwardTimeProvider());

        await service.EvaluateAsync();
        await service.EvaluateAsync();

        Assert.Equal(1, recoverCalls);
        Assert.Equal(ExpectedSwitchB, switcher.ConnectAttempts);
        Assert.Equal(WifiFailoverState.Recovered, service.Status.State);
    }

    private sealed class AsyncStubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public void FallbackTargets_IncludeGlobal204Endpoints_AndMigrateLegacyDefaults()
    {
        Assert.Contains("https://cp.cloudflare.com/generate_204", NetworkProbeService.FallbackExternalTargets);
        Assert.Contains("https://www.gstatic.com/generate_204", NetworkProbeService.FallbackExternalTargets);

        Assert.Equal(
            NetworkProbeService.DefaultFallbackExternalTargets,
            NetworkProbeService.NormalizeOrMigrateFallbackTargets(null));
        Assert.Equal(
            NetworkProbeService.DefaultFallbackExternalTargets,
            NetworkProbeService.NormalizeOrMigrateFallbackTargets(NetworkProbeService.LegacyFallbackExternalTargets));
        Assert.Equal("", NetworkProbeService.NormalizeOrMigrateFallbackTargets(""));
        Assert.Equal("https://custom.test/204", NetworkProbeService.NormalizeOrMigrateFallbackTargets(" https://custom.test/204 "));
    }

    [Fact]
    public async Task NetworkProbe_RacesDirectAndSystemProxy_AndSkipsProxyForCampusHost()
    {
        int proxyCalls = 0;
        using var slowDirect = new AsyncStubHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri?.Host == "www.baidu.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://wappass.baidu.com/static/captcha/tuxing.html");
                return redirect;
            }
            if (req.RequestUri?.Host == "www.snnu.edu.cn")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var fastProxy = new AsyncStubHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref proxyCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        using var probe = new NetworkProbeService(slowDirect, fastProxy, hasSystemProxy: _ => true);

        // 直连慢/被墙时，系统代理 204 竞速胜出且无需干等直连 5 秒超时
        var viaProxy = await probe.ProbeAsync(
            "https://cp.cloudflare.com/generate_204",
            TimeSpan.FromSeconds(2),
            allowProxyFallback: true,
            CancellationToken.None);
        Assert.True(viaProxy.Success);
        Assert.Contains("代理", viaProxy.Detail);
        Assert.True(viaProxy.LatencyMs < 1500, $"Expected fast proxy race win, got {viaProxy.LatencyMs} ms");

        // 校内域名绝不走系统代理兜底
        int beforeCampus = Volatile.Read(ref proxyCalls);
        var campus = await probe.ProbeAsync(
            "https://www.snnu.edu.cn",
            TimeSpan.FromSeconds(2),
            allowProxyFallback: true,
            CancellationToken.None);
        Assert.False(campus.Success);
        Assert.Equal(beforeCampus, Volatile.Read(ref proxyCalls));

        // 关闭代理兜底开关时，不走系统代理
        int beforeDisabled = Volatile.Read(ref proxyCalls);
        var disabled = await probe.ProbeAsync(
            "https://www.baidu.com",
            TimeSpan.FromSeconds(2),
            allowProxyFallback: false,
            CancellationToken.None);
        Assert.False(disabled.Success);
        Assert.Equal(beforeDisabled, Volatile.Read(ref proxyCalls));
    }

    [Fact]
    public async Task Service_DoesNotSwitchWifi_WhenProxyActiveAndOnlyGlobalFallback204Succeeds()
    {
        var store = new MemoryCredentialSource
        {
            Settings = new AppSettings
            {
                WifiFailoverEnabled = true,
                WifiFailoverRounds = 2,
                DeviceGuardExternalProbeTarget = NetworkProbeService.DefaultExternalTarget,
                DeviceGuardFallbackExternalProbeTargets = NetworkProbeService.DefaultFallbackExternalTargets,
                ConnectionRules = new List<ConnectionRule>
                {
                    SsidRule("r1", "SNNU-A"),
                    SsidRule("r2", "SNNU-B")
                }
            }
        };

        // 模拟全局/TUN 代理：国内站点全部超时或 302 失败，仅海外 204 通过
        var probe = new FakeNetworkProbe
        {
            ResultForTarget = target => string.Equals(target, "https://cp.cloudflare.com/generate_204", StringComparison.OrdinalIgnoreCase)
        };
        var switcher = new FakeWifiSwitcher
        {
            Available = new List<AvailableWifiNetwork> { Net("SNNU-A", isConnected: true), Net("SNNU-B") }
        };
        int recoverCalls = 0;

        await using var service = new WifiFailoverService(
            store,
            probe,
            switcher,
            () => { },
            recoverCurrentWifi: _ => { recoverCalls++; return Task.FromResult(true); },
            timeProvider: new FastForwardTimeProvider());

        await service.EvaluateAsync();
        await service.EvaluateAsync();
        await service.EvaluateAsync();

        Assert.Equal(0, recoverCalls);
        Assert.Empty(switcher.ConnectAttempts);
        Assert.Equal(0, service.Status.FailedRounds);
        Assert.Equal(WifiFailoverState.Watching, service.Status.State);
    }

    [Fact]
    public void VirtualAdapterHints_FilterModernProxyTunAdapters_WithoutBlockingPhysicalNics()
    {
        Assert.True(PhysicalNetworkSelector.IsVirtualAdapterDescription("FlClash TUN"));
        Assert.True(PhysicalNetworkSelector.IsVirtualAdapterDescription("NekoBox Tunnel"));
        Assert.True(PhysicalNetworkSelector.IsVirtualAdapterDescription("Hiddify Next TUN"));
        Assert.True(PhysicalNetworkSelector.IsVirtualAdapterDescription("Cloudflare WARP"));
        Assert.True(PhysicalNetworkSelector.IsVirtualAdapterDescription("utun3"));
        Assert.False(PhysicalNetworkSelector.IsVirtualAdapterDescription("MediaTek Wi-Fi 6E MT7922 (RZ616) 160MHz Wireless LAN Card"));
        Assert.False(PhysicalNetworkSelector.IsVirtualAdapterDescription("Intel(R) Wi-Fi 6 AX201 160MHz"));
        Assert.False(PhysicalNetworkSelector.IsVirtualAdapterDescription("Realtek PCIe GbE Family Controller"));
    }
}
