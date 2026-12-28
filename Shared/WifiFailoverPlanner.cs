using System;
using System.Collections.Generic;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 断网自动换 Wi-Fi 规划器：按用户设定的规则先后顺序，选出下一个尚未尝试且可连接的规则 Wi-Fi。
/// 纯函数实现，便于单元测试覆盖各种边界场景。
/// </summary>
public static class WifiFailoverPlanner
{
    /// <summary>统计已启用且填有 SSID 的无线规则条数。</summary>
    public static int CountEligibleRules(IReadOnlyList<ConnectionRule>? rules)
    {
        if (rules is null || rules.Count == 0) return 0;

        int count = 0;
        foreach (var rule in rules)
        {
            if (IsEligibleRule(rule)) count++;
        }
        return count;
    }

    /// <summary>判断某个 SSID 是否属于已启用的「无线（指定 SSID）」规则。</summary>
    public static bool HasRuleForSsid(IReadOnlyList<ConnectionRule>? rules, string? ssid)
    {
        if (rules is null || rules.Count == 0 || string.IsNullOrWhiteSpace(ssid)) return false;

        string target = ssid.Trim();
        foreach (var rule in rules)
        {
            if (!IsEligibleRule(rule)) continue;
            if (string.Equals(rule.Ssid.Trim(), target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 按规则列表先后顺序选出本次应当尝试的下一个 Wi-Fi。
    /// 返回 null 表示本圈已无可试目标，或当前网络不应被切换（如非规则内的热点）。
    /// </summary>
    public static WifiAutoConnectTarget? SelectNext(
        string? currentSsid,
        IReadOnlyList<ConnectionRule>? rules,
        IReadOnlyList<AvailableWifiNetwork>? available,
        ISet<string>? triedThisRound)
    {
        if (rules is null || rules.Count == 0 || available is null || available.Count == 0)
            return null;

        var orderedSsidRules = new List<ConnectionRule>();
        foreach (var rule in rules)
        {
            if (IsEligibleRule(rule))
                orderedSsidRules.Add(rule);
        }

        // 少于两条规则时无处可切
        if (orderedSsidRules.Count < 2)
            return null;

        string? activeSsid = string.IsNullOrWhiteSpace(currentSsid) ? null : currentSsid.Trim();
        if (activeSsid is not null)
        {
            bool inRules = false;
            foreach (var rule in orderedSsidRules)
            {
                if (string.Equals(rule.Ssid.Trim(), activeSsid, StringComparison.OrdinalIgnoreCase))
                {
                    inRules = true;
                    break;
                }
            }

            // 当前已连着非规则内的无线网络（如个人手机热点），不强行切走
            if (!inRules)
                return null;
        }

        for (int i = 0; i < orderedSsidRules.Count; i++)
        {
            var rule = orderedSsidRules[i];
            string want = rule.Ssid.Trim();

            if (activeSsid is not null && string.Equals(want, activeSsid, StringComparison.OrdinalIgnoreCase))
                continue;

            if (triedThisRound is not null && triedThisRound.Contains(want))
                continue;

            AvailableWifiNetwork? best = null;
            foreach (var net in available)
            {
                if (net is null || !net.Connectable || net.IsConnected) continue;
                if (!net.HasProfile && !net.IsOpenNetwork) continue;
                if (!string.Equals(net.Ssid?.Trim(), want, StringComparison.OrdinalIgnoreCase)) continue;

                if (best is null
                    || (net.HasProfile && !best.HasProfile)
                    || (net.HasProfile == best.HasProfile && net.SignalQuality > best.SignalQuality))
                {
                    best = net;
                }
            }

            if (best is not null)
                return new WifiAutoConnectTarget(rule, best, i);
        }

        return null;
    }

    private static bool IsEligibleRule(ConnectionRule? rule)
        => rule is { Enabled: true, MatchType: ConnectionMatchType.WirelessSsid }
           && !string.IsNullOrWhiteSpace(rule.Ssid);
}
