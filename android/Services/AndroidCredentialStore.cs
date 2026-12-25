using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using SNNUAutoLogin.Services;

namespace SnnuAndroid.Services;

public sealed class EncryptedSecret
{
    public string Iv { get; set; } = "";
    public string Data { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(Dictionary<string, EncryptedSecret>))]
internal partial class AndroidJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Android 本地凭据与配置存储：
/// settings.json 保存非敏感配置，secrets.json 用 AndroidKeyStore AES/GCM/NoPadding 加密保存默认密码和规则密码。
/// </summary>
public sealed class AndroidCredentialStore : ICredentialSource
{
    private const string KeyAlias = "snnu_autologin_aes_key";
    private const string DefaultSecretKey = "__default__";
    private const string Transformation = "AES/GCM/NoPadding";

    private readonly object _gate = new();
    private readonly string _settingsPath;
    private readonly string _secretsPath;
    private Dictionary<string, EncryptedSecret> _secrets = new(StringComparer.Ordinal);
    private AppSettings _settings = new();

    public AppSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    public bool HasPassword
    {
        get
        {
            lock (_gate)
            {
                return HasValidEncryptedEntryLocked(DefaultSecretKey);
            }
        }
    }

    public string LastNotice { get; private set; } = "";

    public AndroidCredentialStore(Context context)
    {
        string dir = context.FilesDir?.AbsolutePath ?? Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
        _secretsPath = Path.Combine(dir, "secrets.json");
    }

    public void Load()
    {
        lock (_gate)
        {
            LoadSettingsLocked();
            LoadSecretsLocked();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_gate)
        {
            _settings = NormalizeSettings(settings);
            WriteSettingsLocked();
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            _settings = NormalizeSettings(_settings);
            WriteSettingsLocked();
        }
    }

    public string LoadPassword()
    {
        lock (_gate)
        {
            return LoadSecretLocked(DefaultSecretKey);
        }
    }

    public string LoadRulePassword(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId)) return "";
        lock (_gate)
        {
            return LoadSecretLocked(ruleId.Trim());
        }
    }

    public bool HasRulePassword(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            return HasValidEncryptedEntryLocked(key.Trim());
        }
    }

    public bool SavePassword(string password)
    {
        lock (_gate)
        {
            return SaveSecretLocked(DefaultSecretKey, password ?? "");
        }
    }

    public bool SaveRulePassword(string key, string password)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            return SaveSecretLocked(key.Trim(), password ?? "");
        }
    }

    private bool HasValidEncryptedEntryLocked(string key) =>
        _secrets.TryGetValue(key, out var entry)
        && !string.IsNullOrWhiteSpace(entry.Iv)
        && !string.IsNullOrWhiteSpace(entry.Data);

    public void DeleteRulePassword(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_gate)
        {
            if (_secrets.Remove(key.Trim()))
                WriteSecretsLocked();
        }
    }

    private void LoadSettingsLocked()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                _settings = new AppSettings();
                return;
            }
            string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize(json, AndroidJsonContext.Default.AppSettings);
            _settings = NormalizeSettings(loaded ?? new AppSettings());
        }
        catch (Exception ex)
        {
            LastNotice = $"配置读取失败，已恢复默认设置：{ex.Message}";
            _settings = new AppSettings();
        }
    }

    private void WriteSettingsLocked()
    {
        string json = JsonSerializer.Serialize(_settings, AndroidJsonContext.Default.AppSettings);
        WriteAtomically(_settingsPath, json);
    }

    private void LoadSecretsLocked()
    {
        try
        {
            if (!File.Exists(_secretsPath))
            {
                _secrets = new Dictionary<string, EncryptedSecret>(StringComparer.Ordinal);
                return;
            }
            string json = File.ReadAllText(_secretsPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize(json, AndroidJsonContext.Default.DictionaryStringEncryptedSecret);
            _secrets = loaded is not null
                ? new Dictionary<string, EncryptedSecret>(loaded, StringComparer.Ordinal)
                : new Dictionary<string, EncryptedSecret>(StringComparer.Ordinal);
        }
        catch
        {
            _secrets = new Dictionary<string, EncryptedSecret>(StringComparer.Ordinal);
        }
    }

    private void WriteSecretsLocked()
    {
        string json = JsonSerializer.Serialize(_secrets, AndroidJsonContext.Default.DictionaryStringEncryptedSecret);
        WriteAtomically(_secretsPath, json);
    }

    private static void WriteAtomically(string path, string content)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private AppSettings NormalizeSettings(AppSettings s)
    {
        s.Account = s.Account?.Trim() ?? "";
        if (!Enum.IsDefined(s.Operator)) s.Operator = Operator.Mobile;
        s.CheckIntervalSeconds = Math.Clamp(s.CheckIntervalSeconds, 4, 120);
        if (s.ReauthenticateIntervalHours < 0) s.ReauthenticateIntervalHours = 0;
        s.DeviceGuardThreshold = Math.Clamp(s.DeviceGuardThreshold, 1, 50);
        s.DeviceGuardProbeTarget = NetworkProbeService.NormalizeTarget(s.DeviceGuardProbeTarget);
        s.DeviceGuardExternalProbeTarget = string.IsNullOrWhiteSpace(s.DeviceGuardExternalProbeTarget)
            ? NetworkProbeService.DefaultExternalTarget
            : s.DeviceGuardExternalProbeTarget.Trim();
        s.DeviceGuardProbeTimeoutSeconds = NetworkProbeService.NormalizeTimeoutSeconds(s.DeviceGuardProbeTimeoutSeconds);
        if (!PortalClient.IsKnownPort(s.DefaultPort)) s.DefaultPort = 8603;

        s.ConnectionRules = ConnectionRuleSet.ValidateSet(s.ConnectionRules, out var dropped);
        if (dropped.Count > 0)
            LastNotice = $"已忽略 {dropped.Count} 条无效连接规则";
        return s;
    }

    private string LoadSecretLocked(string key)
    {
        if (!_secrets.TryGetValue(key, out var entry)) return "";
        if (string.IsNullOrWhiteSpace(entry.Iv) || string.IsNullOrWhiteSpace(entry.Data)) return "";
        try
        {
            var aesKey = GetOrCreateAesKey();
            if (aesKey is null) return "";

            byte[] iv = Convert.FromBase64String(entry.Iv);
            byte[] cipherBytes = Convert.FromBase64String(entry.Data);
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, aesKey, new GCMParameterSpec(128, iv));
            byte[] plain = cipher.DoFinal(cipherBytes) ?? Array.Empty<byte>();
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return "";
        }
    }

    private bool SaveSecretLocked(string key, string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            if (!_secrets.TryGetValue(key, out var previous)) return true;
            _secrets.Remove(key);
            try
            {
                WriteSecretsLocked();
                return true;
            }
            catch (Exception ex)
            {
                _secrets[key] = previous;
                LastNotice = $"密码清除失败：{ex.Message}";
                return false;
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool hadPrevious = _secrets.TryGetValue(key, out var previous);
            try
            {
                var aesKey = GetOrCreateAesKey(forceRegenerate: attempt > 0);
                if (aesKey is null) return false;

                var cipher = Cipher.GetInstance(Transformation)!;
                cipher.Init(CipherMode.EncryptMode, aesKey);
                byte[] iv = cipher.GetIV() ?? Array.Empty<byte>();
                byte[] encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(plaintext)) ?? Array.Empty<byte>();
                _secrets[key] = new EncryptedSecret
                {
                    Iv = Convert.ToBase64String(iv),
                    Data = Convert.ToBase64String(encrypted)
                };
                WriteSecretsLocked();
                return true;
            }
            catch (Exception ex) when (attempt == 0 && IsKeyInvalidationError(ex))
            {
                // AndroidKeyStore 密钥损坏/失效时清空旧密文并重新生成密钥，避免残留不可解密条目被误判为有效
                _secrets.Clear();
                LastNotice = "系统密钥已重置，请重新保存各规则密码";
            }
            catch (Exception ex)
            {
                if (hadPrevious && previous is not null) _secrets[key] = previous;
                else _secrets.Remove(key);
                LastNotice = $"密码加密保存失败：{ex.Message}";
                return false;
            }
        }
        return false;
    }

    private static bool IsKeyInvalidationError(Exception ex) =>
        ex is KeyPermanentlyInvalidatedException or UnrecoverableKeyException or InvalidKeyException;

    private static IKey? GetOrCreateAesKey(bool forceRegenerate = false)
    {
        var ks = KeyStore.GetInstance("AndroidKeyStore");
        if (ks is null) return null;
        ks.Load(null);
        if (forceRegenerate && ks.ContainsAlias(KeyAlias))
        {
            try { ks.DeleteEntry(KeyAlias); } catch { }
        }
        if (ks.ContainsAlias(KeyAlias))
        {
            var existing = ks.GetKey(KeyAlias, null);
            if (existing is not null) return existing;
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore");
        if (generator is null) return null;
        var spec = new KeyGenParameterSpec.Builder(
                KeyAlias,
                KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build();
        generator.Init(spec);
        return generator.GenerateKey();
    }
}
