using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.AgentHost;

/// <summary>后台代理所需的异步凭据与设置存储抽象（Linux Secret Service / macOS Keychain）。</summary>
public interface IAgentCredentials : ICredentialSource
{
    Task LoadAsync(CancellationToken ct);
    Task LoadMissingPasswordsAsync(CancellationToken ct);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken ct);
    Task<bool> SetPasswordAsync(string key, string password, bool save, CancellationToken ct);
}

/// <summary>后台代理所需的网络状态初始化与变更监听抽象。</summary>
public interface IAgentNetworkAccess : INetworkAccessService
{
    Task InitializeAsync(CancellationToken ct);
    Task WatchAsync(Action changed, CancellationToken ct);
}

/// <summary>平台适配器：为共享的 Unix 域套接字后台宿主提供操作系统相关实现。</summary>
public interface IPlatformAgent
{
    string LogTag { get; }
    string RuntimeDirectory { get; }
    string SocketPath { get; }
    string? RecoveryJournalPath => null;
    IAgentCredentials Credentials { get; }
    IAgentNetworkAccess Network { get; }
    string PasswordSaveFallbackMessage { get; }
    string MissingPasswordStatusText { get; }
    IWifiSwitcher? WifiSwitcher => null;
    Task<(bool Success, string Error)> TryApplyAutoStartAsync(bool enabled, CancellationToken ct);
}
