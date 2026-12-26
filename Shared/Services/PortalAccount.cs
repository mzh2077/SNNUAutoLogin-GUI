using System;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 统一解析校园网账号与运营商出口后缀（@mobile / @unicom / @telecom / @campus / @edu）。
/// </summary>
public static class PortalAccount
{
    public static bool TryParseKnownSuffix(string suffix, out Operator op)
    {
        switch (suffix.Trim().ToLowerInvariant())
        {
            case "mobile":
                op = Operator.Mobile;
                return true;
            case "unicom":
                op = Operator.Unicom;
                return true;
            case "telecom":
                op = Operator.Telecom;
                return true;
            case "campus":
            case "edu":
                op = Operator.Campus;
                return true;
            default:
                op = Operator.Campus;
                return false;
        }
    }

    /// <summary>将运营商出口转换为门户表单 yys 字段值。</summary>
    public static string ToFormValue(Operator op) => op switch
    {
        Operator.Mobile => "mobile",
        Operator.Unicom => "unicom",
        Operator.Telecom => "telecom",
        _ => ""
    };

    /// <summary>
    /// 解析用户配置的账号与出口：账号带已知后缀（如 2020xxxx@mobile）时剥离后缀并覆盖出口，
    /// 否则保留原账号并使用配置的 <paramref name="fallbackOperator"/>。
    /// </summary>
    public static (string BaseAccount, Operator Operator) ParseConfigured(string account, Operator fallbackOperator)
    {
        string trimmed = (account ?? "").Trim();
        int at = trimmed.IndexOf('@');
        if (at > 0 && TryParseKnownSuffix(trimmed[(at + 1)..], out var suffixOperator))
            return (trimmed[..at], suffixOperator);

        return (trimmed, fallbackOperator);
    }

    /// <summary>剥离已知出口后缀（用于手动切换出口时保留纯账号）。</summary>
    public static string StripKnownSuffix(string account)
    {
        string value = account ?? "";
        int at = value.IndexOf('@');
        return at > 0 && TryParseKnownSuffix(value[(at + 1)..], out _)
            ? value[..at]
            : value;
    }

    /// <summary>
    /// 根据门户实时返回的在线账号后缀解析当前实际出口：
    /// 不带后缀（或 @campus / @edu / 空后缀）= 校园网直连，@unicom / @mobile / @telecom = 对应运营商；
    /// 门户未返回账号或后缀未知时回退到 <paramref name="fallback"/>。
    /// </summary>
    public static Operator ResolveFromPortalOnlineAccount(string? account, Operator fallback)
    {
        if (string.IsNullOrWhiteSpace(account))
            return fallback;

        string trimmed = account.Trim();
        int at = trimmed.IndexOf('@');
        if (at < 0)
            return Operator.Campus;

        string suffix = trimmed[(at + 1)..].Trim();
        if (suffix.Length == 0)
            return Operator.Campus;

        return TryParseKnownSuffix(suffix, out var op) ? op : fallback;
    }
}
