using System;
using System.Collections.Generic;

namespace SNNUAutoLogin.Services;

public sealed record AvailableWifiNetwork(
    Guid InterfaceGuid,
    string Ssid,
    string ProfileName,
    bool HasProfile,
    bool IsConnected,
    bool Connectable,
    bool IsOpenNetwork,
    uint SignalQuality);

public sealed record WifiAutoConnectTarget(
    ConnectionRule Rule,
    AvailableWifiNetwork Network,
    int RulePriorityIndex);

/// <summary>
/// 按用户设定的规则先后顺序，从检索到的可用 Wi-Fi 列表中选出应当自动连接的目标 SSID。
/// 纯函数实现，便于单元测试覆盖各种网络切换与冷却场景。
/// </summary>
public static class WifiAutoConnectPlanner
{
    public static WifiAutoConnectTarget? SelectTarget(
        NetworkAccessKind currentKind,
        string? currentSsid,
        bool currentSsidReliable,
        IReadOnlyList<ConnectionRule>? rules,
        IReadOnlyList<AvailableWifiNetwork>? available,
        Func<string, bool>? isInCooldown = null)
    {
        if (currentKind == NetworkAccessKind.Wired)
            return null;

        if (rules is null || rules.Count == 0 || available is null || available.Count == 0)
            return null;

        var orderedSsidRules = new List<ConnectionRule>();
        foreach (var rule in rules)
        {
            if (rule is null || !rule.Enabled) continue;
            if (rule.MatchType != ConnectionMatchType.WirelessSsid) continue;
            if (string.IsNullOrWhiteSpace(rule.Ssid)) continue;
            orderedSsidRules.Add(rule);
        }

        if (orderedSsidRules.Count == 0)
            return null;

        int currentRuleIndex = -1;
        string? activeSsid = null;
        if (currentKind == NetworkAccessKind.Wireless
            && currentSsidReliable
            && !string.IsNullOrWhiteSpace(currentSsid))
        {
            activeSsid = currentSsid.Trim();
        }
        else
        {
            foreach (var net in available)
            {
                if (net is { IsConnected: true } && !string.IsNullOrWhiteSpace(net.Ssid))
                {
                    activeSsid = net.Ssid.Trim();
                    break;
                }
            }
        }

        if (activeSsid is not null)
        {
            for (int i = 0; i < orderedSsidRules.Count; i++)
            {
                if (string.Equals(orderedSsidRules[i].Ssid?.Trim(), activeSsid, StringComparison.OrdinalIgnoreCase))
                {
                    currentRuleIndex = i;
                    break;
                }
            }

            // 当前已连着非规则内的无线网络（如个人手机热点），不强行切走
            if (currentRuleIndex < 0)
                return null;
        }
        else if (currentKind == NetworkAccessKind.Wireless)
        {
            // 已连接无线但 SSID 不可靠且无法从可见列表确认，不强行切走
            return null;
        }

        for (int i = 0; i < orderedSsidRules.Count; i++)
        {
            if (currentRuleIndex >= 0 && i >= currentRuleIndex)
                return null;

            var rule = orderedSsidRules[i];
            string want = rule.Ssid.Trim();
            if (isInCooldown is not null && isInCooldown(want))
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
}
