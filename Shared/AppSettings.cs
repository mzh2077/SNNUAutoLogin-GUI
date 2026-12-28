using System.Collections.Generic;

namespace SNNUAutoLogin.Services;

public sealed class AppSettings
{
    public string Account { get; set; } = "";
    public Operator Operator { get; set; } = Operator.Mobile;
    public bool AutoStart { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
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

    /// <summary>探测超时（秒）。</summary>
    public int DeviceGuardProbeTimeoutSeconds { get; set; } = NetworkProbeService.DefaultTimeoutSeconds;

    /// <summary>联网守卫多轮不可达外网时，按连接规则顺序自动切换 Wi-Fi。默认关闭。</summary>
    public bool WifiFailoverEnabled { get; set; }

    /// <summary>连续多少轮不可达外网后触发 Wi-Fi 切换（2~10，默认 3）。</summary>
    public int WifiFailoverRounds { get; set; } = 3;

    /// <summary>一圈候选 Wi-Fi 全部失败后的冷却时间（分钟，1~60，默认 10）。</summary>
    public int WifiFailoverCooldownMinutes { get; set; } = 10;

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
            MinimizeToTray = MinimizeToTray,
            KeepAliveOnLock = KeepAliveOnLock,
            CheckIntervalSeconds = CheckIntervalSeconds,
            ReauthenticateIntervalHours = ReauthenticateIntervalHours,
            DeviceGuardEnabled = DeviceGuardEnabled,
            DeviceGuardThreshold = DeviceGuardThreshold,
            DeviceGuardProbeTarget = DeviceGuardProbeTarget,
            DeviceGuardExternalProbeTarget = DeviceGuardExternalProbeTarget,
            DeviceGuardProbeTimeoutSeconds = DeviceGuardProbeTimeoutSeconds,
            WifiFailoverEnabled = WifiFailoverEnabled,
            WifiFailoverRounds = WifiFailoverRounds,
            WifiFailoverCooldownMinutes = WifiFailoverCooldownMinutes,
            DefaultPort = DefaultPort,
            ConnectionRules = rules
        };
    }
}

