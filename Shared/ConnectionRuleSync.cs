using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SNNUAutoLogin.Services;

/// <summary>粘贴同步连接规则时的应用方式。</summary>
public enum RuleSyncMode
{
    /// <summary>同网络规则覆盖更新，保留本机其余规则。</summary>
    Merge = 0,

    /// <summary>清空本机旧规则，完全替换为导入的规则。</summary>
    Replace = 1
}

public sealed record SyncedRuleEntry(ConnectionRule Rule, string? Password);

public sealed record RuleSyncParseResult(
    bool Success,
    IReadOnlyList<SyncedRuleEntry> Entries,
    IReadOnlyList<string> Warnings,
    string? Error);

public sealed record RuleSyncMergeResult(
    List<ConnectionRule> Rules,
    Dictionary<string, string> PasswordsToSave,
    List<string> CredentialKeysToDelete,
    int AddedCount,
    int UpdatedCount,
    int SkippedCount);

/// <summary>
/// 连接规则剪贴板导出、解析与合并引擎。
/// 通过版本化 JSON + Base64 令牌实现跨设备复制粘贴同步。
/// </summary>
public static class ConnectionRuleSync
{
    public const string Prefix = "SNNU-RULES-V1:";

    private static readonly JsonSerializerOptions ExportOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class PayloadDto
    {
        public int Version { get; set; } = 1;
        public List<RuleDto> Rules { get; set; } = new();
    }

    private sealed class RuleDto
    {
        public ConnectionMatchType MatchType { get; set; }
        public string Ssid { get; set; } = "";
        public string Account { get; set; } = "";
        public Operator Operator { get; set; } = Operator.Mobile;
        public bool Enabled { get; set; } = true;
        public string? Password { get; set; }
    }

    public static string Export(
        IEnumerable<ConnectionRule>? rules,
        Func<string, string>? loadPassword = null,
        bool includePasswords = true)
    {
        var ordered = rules?.Where(r => r is not null).ToList() ?? new List<ConnectionRule>();
        var payload = new PayloadDto { Version = 1 };

        foreach (var r in ordered)
        {
            if (r is null) continue;
            string? pwd = includePasswords && loadPassword is not null
                ? loadPassword(r.CredentialKey)
                : null;
            if (string.IsNullOrEmpty(pwd)) pwd = null;

            payload.Rules.Add(new RuleDto
            {
                MatchType = r.MatchType,
                Ssid = r.MatchType == ConnectionMatchType.WirelessSsid ? (r.Ssid?.Trim() ?? "") : "",
                Account = r.Account?.Trim() ?? "",
                Operator = r.Operator,
                Enabled = r.Enabled,
                Password = pwd
            });
        }

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, ExportOpts);
        return Prefix + Convert.ToBase64String(utf8);
    }

    public static RuleSyncParseResult Parse(string? rawText)
    {
        var empty = Array.Empty<SyncedRuleEntry>();
        var noWarnings = Array.Empty<string>();
        RuleSyncParseResult Fail(string err, IReadOnlyList<string>? warns = null)
            => new(false, empty, warns ?? noWarnings, err);

        if (string.IsNullOrWhiteSpace(rawText))
            return Fail("请先粘贴连接规则文本");

        string trimmed = rawText.Trim();
        string json;
        if (trimmed.StartsWith('{'))
        {
            json = trimmed;
        }
        else if (trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            string body = trimmed[Prefix.Length..];
            var clean = new StringBuilder(body.Length);
            foreach (char ch in body)
            {
                if (!char.IsWhiteSpace(ch)) clean.Append(ch);
            }

            if (clean.Length == 0)
                return Fail("规则文本内容为空");

            try
            {
                byte[] bytes = Convert.FromBase64String(clean.ToString());
                json = Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException)
            {
                return Fail("规则文本格式损坏（Base64 解码失败）");
            }
        }
        else
        {
            return Fail($"格式不正确：请粘贴以 {Prefix} 开头的规则文本");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Fail("规则数据必须是 JSON 对象");

            if (!TryGetPropertyIgnoreCase(root, "version", out var verEl)
                || verEl.ValueKind != JsonValueKind.Number
                || !verEl.TryGetInt32(out int version))
            {
                return Fail("缺少规则版本号");
            }

            if (version != 1)
                return Fail($"不支持的规则版本（v{version}），请更新程序后再同步");

            if (!TryGetPropertyIgnoreCase(root, "rules", out var rulesEl)
                || rulesEl.ValueKind != JsonValueKind.Array)
            {
                return Fail("规则列表格式无效");
            }

            var acceptedRules = new List<ConnectionRule>();
            var entries = new List<SyncedRuleEntry>();
            var warnings = new List<string>();

            foreach (var item in rulesEl.EnumerateArray())
            {
                if (acceptedRules.Count >= ConnectionRuleSet.MaxRules)
                {
                    warnings.Add($"超过最多 {ConnectionRuleSet.MaxRules} 条规则上限，其余已忽略");
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add("跳过一条格式异常的规则");
                    continue;
                }

                if (!TryGetPropertyIgnoreCase(item, "matchType", out var matchEl)
                    || !TryParseEnum(matchEl, out ConnectionMatchType matchType))
                {
                    warnings.Add("跳过一条匹配方式无效的规则");
                    continue;
                }

                Operator op = Operator.Mobile;
                if (TryGetPropertyIgnoreCase(item, "operator", out var opEl)
                    && !TryParseEnum(opEl, out op))
                {
                    warnings.Add("跳过一条出口运营商无效的规则");
                    continue;
                }

                string ssid = TryGetPropertyIgnoreCase(item, "ssid", out var ssidEl) && ssidEl.ValueKind == JsonValueKind.String
                    ? (ssidEl.GetString() ?? "").Trim()
                    : "";
                string account = TryGetPropertyIgnoreCase(item, "account", out var accEl) && accEl.ValueKind == JsonValueKind.String
                    ? (accEl.GetString() ?? "").Trim()
                    : "";
                bool enabled = !TryGetPropertyIgnoreCase(item, "enabled", out var enEl)
                    || enEl.ValueKind != JsonValueKind.False;
                string? password = TryGetPropertyIgnoreCase(item, "password", out var pwdEl) && pwdEl.ValueKind == JsonValueKind.String
                    ? pwdEl.GetString()
                    : null;
                if (string.IsNullOrEmpty(password)) password = null;

                var rule = new ConnectionRule
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MatchType = matchType,
                    Ssid = ssid,
                    Account = account,
                    Operator = op,
                    Enabled = enabled
                };

                var err = ConnectionRuleSet.Validate(rule, acceptedRules);
                if (err is not null)
                {
                    warnings.Add(err);
                    continue;
                }

                acceptedRules.Add(rule);
                entries.Add(new SyncedRuleEntry(rule, password));
            }

            if (entries.Count == 0)
            {
                string reason = warnings.Count > 0
                    ? $"没有可导入的有效规则（{warnings[0]}）"
                    : "该规则文本中没有包含任何连接规则";
                return Fail(reason, warnings);
            }

            return new RuleSyncParseResult(true, entries, warnings, null);
        }
        catch (JsonException)
        {
            return Fail("规则内容解析失败（JSON 格式无效）");
        }
    }

    public static RuleSyncMergeResult Merge(
        IReadOnlyList<ConnectionRule>? existingRules,
        IReadOnlyList<SyncedRuleEntry> incoming,
        RuleSyncMode mode)
    {
        var existing = (existingRules ?? Array.Empty<ConnectionRule>())
            .Where(r => r is not null)
            .Select(r => CloneRule(r, preserveIds: true))
            .ToList();

        var passwordsToSave = new Dictionary<string, string>(StringComparer.Ordinal);
        int added = 0;
        int updated = 0;
        int skipped = 0;

        if (mode == RuleSyncMode.Replace)
        {
            var next = new List<ConnectionRule>();
            foreach (var entry in incoming)
            {
                if (next.Count >= ConnectionRuleSet.MaxRules)
                {
                    skipped++;
                    continue;
                }

                var candidate = CloneRule(entry.Rule, preserveIds: false);
                if (ConnectionRuleSet.Validate(candidate, next) is not null)
                {
                    skipped++;
                    continue;
                }

                next.Add(candidate);
                if (!string.IsNullOrEmpty(entry.Password))
                    passwordsToSave[candidate.CredentialKey] = entry.Password;
                added++;
            }

            var activeKeys = new HashSet<string>(next.Select(r => r.CredentialKey), StringComparer.Ordinal);
            var keysToDelete = existing
                .Select(r => r.CredentialKey)
                .Where(k => !string.IsNullOrWhiteSpace(k) && !activeKeys.Contains(k))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            return new RuleSyncMergeResult(next, passwordsToSave, keysToDelete, added, 0, skipped);
        }

        var merged = new List<ConnectionRule>(existing);
        var byKey = new Dictionary<(ConnectionMatchType, string), ConnectionRule>();
        foreach (var r in merged)
            byKey.TryAdd(MatchKeyOf(r), r);

        foreach (var entry in incoming)
        {
            var key = MatchKeyOf(entry.Rule);
            if (byKey.TryGetValue(key, out var target))
            {
                target.Account = entry.Rule.Account?.Trim() ?? "";
                target.Operator = entry.Rule.Operator;
                target.Enabled = entry.Rule.Enabled;
                target.Ssid = target.MatchType == ConnectionMatchType.WirelessSsid
                    ? (entry.Rule.Ssid?.Trim() ?? "")
                    : "";

                if (!string.IsNullOrEmpty(entry.Password))
                    passwordsToSave[target.CredentialKey] = entry.Password;

                updated++;
                continue;
            }

            if (merged.Count >= ConnectionRuleSet.MaxRules)
            {
                skipped++;
                continue;
            }

            var candidate = CloneRule(entry.Rule, preserveIds: false);
            if (ConnectionRuleSet.Validate(candidate, merged) is not null)
            {
                skipped++;
                continue;
            }

            merged.Add(candidate);
            byKey[key] = candidate;
            if (!string.IsNullOrEmpty(entry.Password))
                passwordsToSave[candidate.CredentialKey] = entry.Password;
            added++;
        }

        return new RuleSyncMergeResult(merged, passwordsToSave, new List<string>(), added, updated, skipped);
    }

    private static (ConnectionMatchType Type, string SsidKey) MatchKeyOf(ConnectionRule r) =>
        (r.MatchType, r.MatchType == ConnectionMatchType.WirelessSsid ? (r.Ssid?.Trim() ?? "").ToLowerInvariant() : "");

    private static ConnectionRule CloneRule(ConnectionRule src, bool preserveIds) => new()
    {
        Id = preserveIds && !string.IsNullOrWhiteSpace(src.Id) ? src.Id : Guid.NewGuid().ToString("N"),
        MatchType = src.MatchType,
        Ssid = src.MatchType == ConnectionMatchType.WirelessSsid ? (src.Ssid?.Trim() ?? "") : "",
        Account = src.Account?.Trim() ?? "",
        Operator = src.Operator,
        Enabled = src.Enabled,
        PasswordRef = preserveIds ? (src.PasswordRef ?? "") : ""
    };

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryParseEnum<TEnum>(JsonElement el, out TEnum value) where TEnum : struct, Enum
    {
        if (el.ValueKind == JsonValueKind.String
            && Enum.TryParse(el.GetString(), ignoreCase: true, out TEnum parsed)
            && Enum.IsDefined(parsed))
        {
            value = parsed;
            return true;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
        {
            var cast = (TEnum)Enum.ToObject(typeof(TEnum), num);
            if (Enum.IsDefined(cast))
            {
                value = cast;
                return true;
            }
        }

        value = default;
        return false;
    }
}
