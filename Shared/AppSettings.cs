using System.Collections.Generic;

namespace SNNUAutoLogin.Services;

public sealed class AppSettings
{
    public string Account { get; set; } = "";
    public Operator Operator { get; set; } = Operator.Mobile;
    public bool AutoStart { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;

    /// <summary>无人值守外网健康监测与受控恢复。默认关闭，启用后需配置至少两个外网探测目标。</summary>
    public bool UnattendedRecoveryEnabled { get; set; }

    /// <summary>维护暂停到期时间（Unix 秒）；0 为不暂停。只暂停自动恢复，允许人工操作。</summary>
    public long RecoveryPauseUntilUnixSeconds { get; set; }
    public bool IsRecoveryPaused(System.DateTimeOffset now) => RecoveryPauseUntilUnixSeconds > now.ToUnixTimeSeconds();
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>锁屏时保持在线：阻止系统因空闲进入睡眠，并在解锁 / 唤醒后立刻补认证。</summary>
    public bool KeepAliveOnLock { get; set; } = true;

    public int CheckIntervalSeconds { get; set; } = 8;

    /// <summary>定时重新认证间隔（小时），0 表示关闭。</summary>
    public int ReauthenticateIntervalHours { get; set; }

    /// <summary>同时在线设备监测开关。默认关闭，老用户升级后行为与从前完全一致。</summary>
    public bool DeviceGuardEnabled { get; set; }

    /// <summary>设备数阈值。语义是「设备数 &gt; 阈值」才触发。</summary>
    public int DeviceGuardThreshold { get; set; } = 2;

    /// <summary>探测目标地址。IP 字面量走 ICMP，域名或 URL 走 HTTP。</summary>
    public string DeviceGuardProbeTarget { get; set; } = NetworkProbeService.DefaultTarget;
    public string DeviceGuardExternalProbeTarget { get; set; } = NetworkProbeService.DefaultExternalTarget;

    /// <summary>主外网目标失败时的备用外网探测地址（逗号或换行分隔，留空则不启用备用）。</summary>
    public string DeviceGuardFallbackExternalProbeTargets { get; set; } = NetworkProbeService.DefaultFallbackExternalTargets;

    /// <summary>公网探测直连失败时是否尝试通过系统代理兜底（默认开启）。</summary>
    public bool DeviceGuardProbeUseProxyFallback { get; set; } = true;

    /// <summary>探测超时（秒）。</summary>
    public int DeviceGuardProbeTimeoutSeconds { get; set; } = NetworkProbeService.DefaultTimeoutSeconds;

    /// <summary>联网守卫多轮不可达外网时，按连接规则顺序自动切换 Wi-Fi。默认关闭。</summary>
    public bool WifiFailoverEnabled { get; set; }

    /// <summary>连续多少轮不可达外网后触发 Wi-Fi 切换（2~10，默认 3）。</summary>
    public int WifiFailoverRounds { get; set; } = 3;

    /// <summary>一圈候选 Wi-Fi 全部失败后的冷却时间（分钟，1~60，默认 10）。</summary>
    public int WifiFailoverCooldownMinutes { get; set; } = 10;

    /// <summary>单次重登或切换 Wi-Fi 后等待认证并恢复外网的超时秒数（15~120，默认 45）。</summary>
    public int WifiFailoverSettleTimeoutSeconds { get; set; } = 45;

    /// <summary>切换到备用 Wi-Fi 恢复上线后是否持续停留在该 Wi-Fi、不自动回切原故障 Wi-Fi（默认开启）。</summary>
    public bool WifiFailoverKeepFallback { get; set; } = true;

    /// <summary>全局默认接入端口。未命中任何连接规则时用它。</summary>
    public int DefaultPort { get; set; } = 8603;

    /// <summary>连接规则集合。默认空。</summary>
    public List<ConnectionRule> ConnectionRules { get; set; } = new();

    /// <summary>生成独立的深拷贝快照，避免后台巡检与 UI 编辑共享同一可变集合。</summary>
    public AppSettings Clone()
    {
        var rules = new List<ConnectionRule>(ConnectionRules?.Count ?? 0);
        if (ConnectionRules is not null)
        {
            foreach (var r in ConnectionRules)
            {
                if (r is null) continue;
                rules.Add(new ConnectionRule
                {
                    Id = r.Id,
                    Enabled = r.Enabled,
                    MatchType = r.MatchType,
                    Ssid = r.Ssid,
                    Account = r.Account,
                    Operator = r.Operator,
                    PasswordRef = r.PasswordRef
                });
            }
        }

        return new AppSettings
        {
            Account = Account,
            Operator = Operator,
            AutoStart = AutoStart,
            AutoReconnect = AutoReconnect,
            UnattendedRecoveryEnabled = UnattendedRecoveryEnabled,
            RecoveryPauseUntilUnixSeconds = RecoveryPauseUntilUnixSeconds,
            MinimizeToTray = MinimizeToTray,
            KeepAliveOnLock = KeepAliveOnLock,
            CheckIntervalSeconds = CheckIntervalSeconds,
            ReauthenticateIntervalHours = ReauthenticateIntervalHours,
            DeviceGuardEnabled = DeviceGuardEnabled,
            DeviceGuardThreshold = DeviceGuardThreshold,
            DeviceGuardProbeTarget = DeviceGuardProbeTarget,
            DeviceGuardExternalProbeTarget = DeviceGuardExternalProbeTarget,
            DeviceGuardFallbackExternalProbeTargets = DeviceGuardFallbackExternalProbeTargets,
            DeviceGuardProbeUseProxyFallback = DeviceGuardProbeUseProxyFallback,
            DeviceGuardProbeTimeoutSeconds = DeviceGuardProbeTimeoutSeconds,
            WifiFailoverEnabled = WifiFailoverEnabled,
            WifiFailoverRounds = WifiFailoverRounds,
            WifiFailoverCooldownMinutes = WifiFailoverCooldownMinutes,
            WifiFailoverSettleTimeoutSeconds = WifiFailoverSettleTimeoutSeconds,
            WifiFailoverKeepFallback = WifiFailoverKeepFallback,
            DefaultPort = DefaultPort,
            ConnectionRules = rules
        };
    }
}

