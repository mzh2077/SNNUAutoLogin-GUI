using System.Collections.Concurrent;
using System.Text.Json;
using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// macOS 上的设置与凭据。设置写 Application Support 下的 settings.json，
/// 密码存系统钥匙串（用系统自带的 /usr/bin/security 读写通用密码条目）。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
internal sealed class MacCredentials : IAgentCredentials
{
    private const string DefaultKey = "default";
    private const string KeychainService = "snnuautologin";
    private static string SettingsPath => Path.Combine(MacPaths.ConfigDirectory, "settings.json");
    private readonly ConcurrentDictionary<(string Key, string Account), string> _passwords = new();
    private AppSettings _settings = new() { AutoStart = false, AutoReconnect = false };

    public AppSettings Settings => Volatile.Read(ref _settings);
    public string LoadPassword() => LoadRulePassword(DefaultKey);
    public bool HasPassword => LoadPassword().Length != 0;

    public string LoadRulePassword(string ruleId)
    {
        string? account = AccountFor(ruleId, Settings);
        return account is not null && _passwords.TryGetValue((ruleId, account), out var value) ? value : "";
    }

    private static string? AccountFor(string key, AppSettings settings) =>
        key == DefaultKey
            ? settings.Account
            : settings.ConnectionRules.FirstOrDefault(r => r.CredentialKey == key)?.Account;

    private static string KeychainAccount(string key, string account) => $"{key}:{account}";

    public async Task LoadAsync(CancellationToken ct)
    {
        if (File.Exists(SettingsPath))
        {
            await using var file = File.OpenRead(SettingsPath);
            var saved = await JsonSerializer.DeserializeAsync<AppSettings>(file, AgentClient.Json, ct)
                ?? throw new IOException("设置文件为空");
            Validate(saved);
            Volatile.Write(ref _settings, saved);
        }
        await LoadMissingPasswordsAsync(ct);
    }

    public async Task LoadMissingPasswordsAsync(CancellationToken ct)
    {
        var settings = Settings;
        var keys = settings.ConnectionRules.Select(r => r.CredentialKey).Prepend(DefaultKey).Distinct();
        using var lookupBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookupBudget.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            foreach (var key in keys)
            {
                var account = AccountFor(key, settings);
                if (string.IsNullOrEmpty(account) || _passwords.ContainsKey((key, account))) continue;
                var value = await MacProcess.RunAsync("/usr/bin/security",
                    ["find-generic-password", "-s", KeychainService, "-a", KeychainAccount(key, account), "-w"],
                    lookupBudget.Token, seconds: 4);
                if (!string.IsNullOrEmpty(value)) _passwords.TryAdd((key, account), value);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken ct)
    {
        Validate(settings);
        Directory.CreateDirectory(MacPaths.ConfigDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = SettingsPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                await JsonSerializer.SerializeAsync(file, settings, AgentClient.Json, ct);
            }
            File.Move(temporary, SettingsPath, overwrite: true);
            Volatile.Write(ref _settings, settings);
        }
        finally { File.Delete(temporary); }
    }

    public async Task<bool> SetPasswordAsync(string key, string password, bool save, CancellationToken ct)
    {
        var account = AccountFor(key, Settings);
        if (string.IsNullOrEmpty(account))
            throw new InvalidOperationException("请先保存该账号或连接规则");
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("密码为空");
        _passwords[(key, account)] = password;
        if (!save) return true;
        // 通过 /usr/bin/security -i 标准输入 + -X <hex> 写入钥匙串，避免明文密码出现在命令行参数 (argv) 中
        string hexPassword = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(password));
        string escapedAccount = KeychainAccount(key, account).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "");
        string command = $"add-generic-password -U -s \"{KeychainService}\" -a \"{escapedAccount}\" -X {hexPassword}\n";
        return await MacProcess.RunAsync("/usr/bin/security", ["-i"], ct, input: command, seconds: 15) is not null;
    }

    private static void Validate(AppSettings settings)
    {
        settings.Account = (settings.Account ?? "").Trim();
        if (!Enum.IsDefined(settings.Operator)) throw new InvalidOperationException("运营商出口无效");
        if (settings.CheckIntervalSeconds is < 4 or > 120) throw new InvalidOperationException("巡检间隔应为 4–120 秒");
        if (settings.DeviceGuardThreshold is < 1 or > 50) throw new InvalidOperationException("设备数阈值应为 1–50");
        settings.DeviceGuardProbeTarget = ValidateProbeTarget(settings.DeviceGuardProbeTarget);
        settings.DeviceGuardExternalProbeTarget = ValidateProbeTarget(settings.DeviceGuardExternalProbeTarget);
        settings.DeviceGuardFallbackExternalProbeTargets = settings.DeviceGuardFallbackExternalProbeTargets is null
            ? NetworkProbeService.DefaultFallbackExternalTargets
            : NetworkProbeService.NormalizeTargetList(settings.DeviceGuardFallbackExternalProbeTargets);
        if (settings.DeviceGuardProbeTimeoutSeconds is < 1 or > 30)
            throw new InvalidOperationException("探测超时应为 1–30 秒");
        if (settings.WifiFailoverRounds is < WifiFailoverService.MinRounds or > WifiFailoverService.MaxRounds)
            throw new InvalidOperationException("断网换 Wi-Fi 连续轮数应为 2–10");
        if (settings.WifiFailoverCooldownMinutes is < WifiFailoverService.MinCooldownMinutes or > WifiFailoverService.MaxCooldownMinutes)
            throw new InvalidOperationException("断网换 Wi-Fi 冷却时间应为 1–60 分钟");
        if (settings.WifiFailoverSettleTimeoutSeconds is < WifiFailoverService.MinSettleTimeoutSeconds or > WifiFailoverService.MaxSettleTimeoutSeconds)
            throw new InvalidOperationException("单次认证等待超时应为 15–120 秒");
        ValidateRules(settings);
    }

    private static string ValidateProbeTarget(string? value)
    {
        string target = (value ?? "").Trim();
        if (!NetworkProbeService.IsValidTarget(target)
            || (!System.Net.IPAddress.TryParse(target, out _)
                && (!Uri.TryCreate(target.Contains("://", StringComparison.Ordinal) ? target : "http://" + target,
                        UriKind.Absolute, out var address)
                    || address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0 || address.Host.Length == 0)))
            throw new InvalidOperationException("探测地址无效");
        return target;
    }

    private static void ValidateRules(AppSettings settings)
    {
        if (settings.ConnectionRules is null || settings.ConnectionRules.Count > ConnectionRuleSet.MaxRules)
            throw new InvalidOperationException("连接规则数量无效");
        var accepted = new List<ConnectionRule>();
        foreach (var rule in settings.ConnectionRules)
        {
            if (rule is null || !Guid.TryParse(rule.Id, out _)
                || accepted.Any(other => other.Id == rule.Id))
                throw new InvalidOperationException("连接规则标识缺失或重复");
            rule.PasswordRef = rule.Id;
            var error = ConnectionRuleSet.Validate(rule, accepted);
            if (error is not null) throw new InvalidOperationException(error);
            accepted.Add(rule);
        }
    }
}
