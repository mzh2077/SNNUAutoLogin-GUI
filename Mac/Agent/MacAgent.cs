using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// macOS 后台代理。核心状态机与 Unix 域套接字协议宿主均来自 Shared，
/// 这里只提供 macOS 路径、钥匙串、networksetup 与 launchd 适配。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
internal sealed class MacAgent : IAsyncDisposable
{
    private readonly AgentHostServer _server;

    public MacAgent(bool autoStart, PortalClient? portal = null)
    {
        _server = new AgentHostServer(new MacPlatformAgent(), autoStart, portal);
    }

    public Task RunAsync(CancellationToken ct) => _server.RunAsync(ct);

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private sealed class MacPlatformAgent : IPlatformAgent
    {
        public MacPlatformAgent()
        {
            var network = new MacNetworkAccess();
            Network = network;
            WifiSwitcher = new MacWifiSwitcher(network);
        }

        public string LogTag => "MacAgent";
        public string RuntimeDirectory => MacPaths.AppDirectory;
        public string SocketPath => MacPaths.SocketPath;
        public string RecoveryJournalPath => System.IO.Path.Combine(MacPaths.ConfigDirectory, "recovery-history.json");
        public IAgentCredentials Credentials { get; } = new MacCredentials();
        public IAgentNetworkAccess Network { get; }
        public IWifiSwitcher? WifiSwitcher { get; }
        public string PasswordSaveFallbackMessage => "钥匙串不可写，密码仅保留在当前后台进程。";
        public string MissingPasswordStatusText => "未配置密码，或钥匙串不可用／尚未解锁";

        public async Task<(bool Success, string Error)> TryApplyAutoStartAsync(bool enabled, CancellationToken ct)
        {
            bool ok = await LaunchAgentService.SetEnabledAsync(enabled, ct).ConfigureAwait(false);
            return ok
                ? (true, "")
                : (false, "无法更新登录项。请确认后台程序已移出下载目录并位于可执行路径。");
        }
    }
}
