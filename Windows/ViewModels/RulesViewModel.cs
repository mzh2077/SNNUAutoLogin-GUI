using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

/// <summary>连接规则列表调序与状态文案的纯逻辑 ViewModel。</summary>
public sealed partial class RulesViewModel : ObservableObject
{
    public static bool MoveRule(IList<ConnectionRule> rules, int index, int delta)
    {
        if (rules is null) return false;
        int target = index + delta;
        if (index < 0 || index >= rules.Count || target < 0 || target >= rules.Count || index == target)
            return false;

        (rules[index], rules[target]) = (rules[target], rules[index]);
        return true;
    }

    public static string DescribeFallbackHint(bool hasRules) =>
        hasRules
            ? "未命中上方规则的网络，自动回落到全局默认账号与出口。"
            : "尚未添加连接规则，所有网络均使用全局默认账号与出口。";
}
