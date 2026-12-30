using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SNNUAutoLogin.Services;

/// <summary>后端状态，供诊断与测试确认当前走的是 Rust 还是 C# 回退实现。</summary>
public static class BackendInfo
{
    /// <summary>原生 snnu_core 库是否已加载。</summary>
    public static bool RustAvailable => RustBackend.IsAvailable;

    /// <summary>原生后端版本号；不可用时为空串。</summary>
    public static string RustVersion => RustBackend.Version ?? "";

    /// <summary>当前生效的后端：`rust` 或 `csharp`（回退）。</summary>
    public static string Active => RustBackend.IsAvailable ? "rust" : "csharp";
}

/// <summary>
/// Rust 后端（`snnu_core.dll`）的 P/Invoke 门面。
///
/// 设计原则：只暴露纯函数式的解析 / 地址构造 / 规则计算，C# <see cref="PortalClient"/>、
/// <see cref="DeviceListParser"/> 等公开类型与签名保持不变，前端（Windows 项目）不需要改一行。
/// 原生库不存在或返回异常时由调用方回退到原有 C# 实现，保证非 Windows 平台与旧环境仍可构建。
/// </summary>
internal static class RustBackend
{
    private const string LibName = "snnu_core";

    private static readonly string? LoadedVersion = TryLoadVersion();

    public static bool IsAvailable => LoadedVersion is not null;

    public static string? Version => LoadedVersion;

    private static string? TryLoadVersion()
    {
        try
        {
            var ptr = snnu_core_version();
            var version = TakeString(ptr);
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static string? TakeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            snnu_core_free(ptr);
        }
    }

    private static string? CallString(Func<IntPtr> call)
    {
        if (!IsAvailable) return null;
        try
        {
            return TakeString(call());
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions RuleJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class RuleDto
    {
        public string Id { get; init; } = "";
        public int MatchType { get; init; }
        public string Ssid { get; init; } = "";
        public string Account { get; init; } = "";
        public int Operator { get; init; }
        public bool Enabled { get; init; }
        public string PasswordRef { get; init; } = "";

        public static RuleDto From(ConnectionRule rule) => new()
        {
            Id = rule.Id ?? "",
            MatchType = (int)rule.MatchType,
            Ssid = rule.Ssid ?? "",
            Account = rule.Account ?? "",
            Operator = (int)rule.Operator,
            Enabled = rule.Enabled,
            PasswordRef = rule.PasswordRef ?? ""
        };
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>调用 Rust 解析在线设备列表；解析失败时返回 false，由调用方回退。</summary>
    public static bool TryParseDeviceList(string? html, string? currentIp, out List<OnlineDevice> devices)
    {
        devices = new List<OnlineDevice>();
        var raw = CallString(() => snnu_parse_device_list(html, currentIp));
        if (raw is null) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;

            var parsed = new List<OnlineDevice>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var ip = GetString(item, "ip") ?? "";
                if (ip.Length == 0) continue;

                var sessionId = GetString(item, "sessionId");
                parsed.Add(new OnlineDevice
                {
                    Ip = ip,
                    Mac = GetString(item, "mac") ?? "",
                    LoginTime = GetString(item, "loginTime") ?? "",
                    DeviceName = GetString(item, "deviceName") ?? "",
                    Location = GetString(item, "location") ?? "",
                    SessionId = string.IsNullOrEmpty(sessionId) ? null : sessionId,
                    IsCurrent = item.TryGetProperty("isCurrent", out var current)
                                && current.ValueKind == JsonValueKind.True
                });
            }
            devices = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryBuildForceOfflineUrl(string frameUrl, string sessionId, out string url)
    {
        url = "";
        var raw = CallString(() => snnu_build_force_offline_url(frameUrl, sessionId));
        if (raw is null) return false;
        url = raw;
        return true;
    }

    public static bool TryBuildDisconnectUrl(string portalRoot, out string url)
    {
        url = "";
        var raw = CallString(() => snnu_build_disconnect_url(portalRoot));
        if (raw is null) return false;
        url = raw;
        return true;
    }

    public static bool TryParseLoginPage(string html, Uri? baseUri, out LoginPage page)
    {
        page = new LoginPage();
        var raw = CallString(() => snnu_parse_login_page(html, baseUri?.ToString()));
        if (raw is null) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var parsed = new LoginPage
            {
                BaseUri = baseUri,
                FormAction = GetString(root, "formAction"),
                CaptchaField = GetString(root, "captchaField"),
                CaptchaImageUrl = GetString(root, "captchaImageUrl"),
                HasPasswordField = root.TryGetProperty("hasPasswordField", out var hasPassword)
                                   && hasPassword.ValueKind == JsonValueKind.True
            };

            if (root.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in hidden.EnumerateObject())
                    parsed.Hidden[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : "";
            }
            page = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryExtractDeviceFrameUrl(string html, out string? url)
    {
        url = null;
        var raw = CallString(() => snnu_extract_device_frame_url(html));
        if (raw is null) return false;
        url = raw.Length == 0 ? null : raw;
        return true;
    }

    public static bool TryExtractOnlineFields(
        string html, out (string? Account, string? Ip, string? Time) fields)
    {
        fields = (null, null, null);
        var raw = CallString(() => snnu_extract_online_fields(html));
        if (raw is null) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            fields = (GetString(root, "account"), GetString(root, "ip"), GetString(root, "time"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryExtractError(string html, out string? error)
    {
        error = null;
        var raw = CallString(() => snnu_extract_error(html));
        if (raw is null) return false;
        error = raw.Length == 0 ? null : raw;
        return true;
    }

    // 字符串参数全部显式用 LPUTF8Str 按 UTF-8 封送，Rust 侧按 UTF-8 读取。
#pragma warning disable CA2101
    /// <summary>调用 Rust 校验单条连接规则；成功时 error 为空表示合法。</summary>
    public static bool TryValidateRule(
        ConnectionRule? rule, IReadOnlyList<ConnectionRule>? all, out string error)
    {
        error = "";
        if (!IsAvailable || rule is null) return false;

        string ruleJson = JsonSerializer.Serialize(RuleDto.From(rule), RuleJsonOptions);
        var dtos = new List<RuleDto>();
        if (all is not null)
        {
            foreach (var item in all)
            {
                if (item is not null) dtos.Add(RuleDto.From(item));
            }
        }
        string allJson = JsonSerializer.Serialize(dtos, RuleJsonOptions);

        var raw = CallString(() => snnu_validate_rule(ruleJson, allJson));
        if (raw is null) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("ok", out var ok)
                || (ok.ValueKind != JsonValueKind.True && ok.ValueKind != JsonValueKind.False))
                return false;
            error = GetString(root, "error") ?? "";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_core_version();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snnu_core_free(IntPtr ptr);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_parse_device_list(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? pageHtml,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? currentIp);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_build_force_offline_url(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? frameUrl,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sessionId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_build_disconnect_url(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? portalRoot);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_parse_login_page(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? pageHtml,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? baseUri);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_extract_device_frame_url(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? pageHtml);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_extract_online_fields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? pageHtml);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_extract_error(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? pageHtml);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snnu_validate_rule(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? ruleJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? allJson);
#pragma warning restore CA2101
}
