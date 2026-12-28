using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

/// <summary>
/// Android 端的设置与凭据保存。
/// 设置写到应用私有目录的 settings.json；密码用 Android Keystore 里的 AES-GCM 密钥加密后写到 secrets.json。
/// </summary>
public sealed class AndroidCredentials : ICredentialSource
{
    private const string DefaultKey = "default";
    private const string KeyAlias = "snnuautologin_secrets_v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;
    private readonly string _secretsPath;
    private readonly bool _persist;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, string> _passwords = new(StringComparer.Ordinal);
    private AppSettings _settings = new();
    private bool _loaded;

    public AndroidCredentials(Context context, bool persist = true)
    {
        _persist = persist;
        string directory = context.FilesDir!.AbsolutePath;
        _settingsPath = Path.Combine(directory, "settings.json");
        _secretsPath = Path.Combine(directory, "secrets.json");
    }

    public AppSettings Settings => Volatile.Read(ref _settings);

    public bool HasPassword => LoadPassword().Length != 0;

    public string LoadPassword() => LoadRulePassword(DefaultKey);

    public string LoadRulePassword(string ruleId)
    {
        string key = string.IsNullOrWhiteSpace(ruleId) ? DefaultKey : ruleId;
        return _passwords.TryGetValue(key, out var value) ? value : "";
    }

    public void Load()
    {
        if (_loaded) return;
        _loaded = true;
        if (!_persist) return;

        try
        {
            if (File.Exists(_settingsPath))
            {
                var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath, Encoding.UTF8), JsonOptions);
                if (saved is not null)
                {
                    Validate(saved);
                    Volatile.Write(ref _settings, saved);
                }
            }
        }
        catch (Exception)
        {
            // 设置损坏时用默认值继续运行，避免应用启动失败
            Volatile.Write(ref _settings, new AppSettings());
        }

        try
        {
            if (File.Exists(_secretsPath))
            {
                var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(_secretsPath, Encoding.UTF8), JsonOptions);
                if (stored is not null)
                {
                    foreach (var pair in stored)
                    {
                        string? plain = Unprotect(pair.Value);
                        if (!string.IsNullOrEmpty(plain)) _passwords[pair.Key] = plain;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 密钥或密文不可用时只丢失已保存的密码，账号设置仍保留
        }
    }

    public bool SaveSettings(AppSettings settings, out string? error)
    {
        try
        {
            Validate(settings);
            if (!_persist)
            {
                lock (_gate) Volatile.Write(ref _settings, settings);
                error = null;
                return true;
            }
            lock (_gate)
            {
                string temporary = _settingsPath + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions), new UTF8Encoding(false));
                    File.Move(temporary, _settingsPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
                }
                Volatile.Write(ref _settings, settings);
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool SavePassword(string password)
        => SaveRulePassword(DefaultKey, password);

    public bool SaveRulePassword(string key, string password)
    {
        if (string.IsNullOrWhiteSpace(key)) key = DefaultKey;
        try
        {
            if (!_persist)
            {
                if (string.IsNullOrEmpty(password)) _passwords.TryRemove(key, out _);
                else _passwords[key] = password;
                return true;
            }
            if (string.IsNullOrEmpty(password))
            {
                _passwords.TryRemove(key, out _);
                return WriteSecrets();
            }
            _passwords[key] = password;
            return WriteSecrets();
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool DeleteRulePassword(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        try
        {
            _passwords.TryRemove(key, out _);
            return _persist ? WriteSecrets() : true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool WriteSecrets()
    {
        lock (_gate)
        {
            var payload = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in _passwords)
            {
                string? protectedValue = Protect(pair.Value);
                if (protectedValue is null) return false;
                payload[pair.Key] = protectedValue;
            }
            string temporary = _secretsPath + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(payload, JsonOptions), new UTF8Encoding(false));
                File.Move(temporary, _secretsPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
            }
            return true;
        }
    }

    private static IKey EnsureKey()
    {
        var keyStore = KeyStore.GetInstance("AndroidKeyStore")!;
        keyStore.Load(null);
        if (!keyStore.ContainsAlias(KeyAlias))
        {
            var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
            var spec = new KeyGenParameterSpec.Builder(
                    KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)!
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
                .Build();
            generator.Init(spec);
            generator.GenerateKey();
        }
        return keyStore.GetKey(KeyAlias, null)!;
    }

    private static string? Protect(string plain)
    {
        try
        {
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.EncryptMode, EnsureKey());
            byte[] encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(plain))!;
            byte[] iv = cipher.GetIV()!;
            return Convert.ToBase64String(iv) + "." + Convert.ToBase64String(encrypted);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("SNNUAutoLogin", "凭据加密失败: " + ex);
            return null;
        }
    }

    private static string? Unprotect(string value)
    {
        try
        {
            int split = value.IndexOf('.');
            if (split <= 0) return null;
            byte[] iv = Convert.FromBase64String(value[..split]);
            byte[] data = Convert.FromBase64String(value[(split + 1)..]);
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.DecryptMode, EnsureKey(), new GCMParameterSpec(128, iv));
            return Encoding.UTF8.GetString(cipher.DoFinal(data)!);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("SNNUAutoLogin", "凭据解密失败: " + ex);
            return null;
        }
    }

    private static void Validate(AppSettings settings)
    {
        settings.Account = (settings.Account ?? "").Trim();
        if (!Enum.IsDefined(settings.Operator)) throw new InvalidOperationException("运营商出口无效");
        if (settings.CheckIntervalSeconds is < 4 or > 120) settings.CheckIntervalSeconds = 8;
        if (settings.DeviceGuardThreshold is < 1 or > 50) settings.DeviceGuardThreshold = 2;
        settings.DeviceGuardProbeTarget = NetworkProbeService.NormalizeTarget(settings.DeviceGuardProbeTarget);
        settings.DeviceGuardExternalProbeTarget = NetworkProbeService.IsValidTarget(settings.DeviceGuardExternalProbeTarget)
            ? settings.DeviceGuardExternalProbeTarget.Trim()
            : NetworkProbeService.DefaultExternalTarget;
        settings.DeviceGuardFallbackExternalProbeTargets = settings.DeviceGuardFallbackExternalProbeTargets is null
            ? NetworkProbeService.DefaultFallbackExternalTargets
            : NetworkProbeService.NormalizeTargetList(settings.DeviceGuardFallbackExternalProbeTargets);
        settings.DeviceGuardProbeTimeoutSeconds = NetworkProbeService.NormalizeTimeoutSeconds(settings.DeviceGuardProbeTimeoutSeconds);
        settings.WifiFailoverRounds = WifiFailoverService.NormalizeRounds(settings.WifiFailoverRounds);
        settings.WifiFailoverCooldownMinutes = WifiFailoverService.NormalizeCooldownMinutes(settings.WifiFailoverCooldownMinutes);
        settings.WifiFailoverSettleTimeoutSeconds = WifiFailoverService.NormalizeSettleTimeoutSeconds(settings.WifiFailoverSettleTimeoutSeconds);
        if (settings.ReauthenticateIntervalHours is < 0 or > 8760) settings.ReauthenticateIntervalHours = 0;
        if (!PortalClient.IsKnownPort(settings.DefaultPort)) settings.DefaultPort = 8603;

        settings.ConnectionRules ??= new List<ConnectionRule>();
        if (settings.ConnectionRules.Count > ConnectionRuleSet.MaxRules)
            throw new InvalidOperationException("连接规则数量过多");

        var accepted = new List<ConnectionRule>();
        foreach (var rule in settings.ConnectionRules)
        {
            if (rule is null || !Guid.TryParse(rule.Id, out _)
                || accepted.Any(other => string.Equals(other.Id, rule.Id, StringComparison.Ordinal)))
                throw new InvalidOperationException("连接规则标识缺失或重复");
            rule.PasswordRef = rule.Id;
            var error = ConnectionRuleSet.Validate(rule, accepted);
            if (error is not null) throw new InvalidOperationException(error);
            accepted.Add(rule);
        }
    }
}
