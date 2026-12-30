using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Linux;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class LinuxAgent : IAsyncDisposable
{
    private readonly AgentHostServer _server;

    public LinuxAgent(bool autoStart, PortalClient? portal = null)
    {
        _server = new AgentHostServer(new LinuxPlatformAgent(), autoStart, portal);
    }

    public Task RunAsync(CancellationToken ct) => _server.RunAsync(ct);

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private sealed class LinuxPlatformAgent : IPlatformAgent
    {
        public LinuxPlatformAgent()
        {
            var network = new LinuxNetworkAccess();
            Network = network;
            WifiSwitcher = new LinuxWifiSwitcher(network);
        }

        public string LogTag => "LinuxAgent";
        public string RuntimeDirectory => AgentPaths.RuntimeDirectory;
        public string SocketPath => AgentPaths.SocketPath;
        public string RecoveryJournalPath => System.IO.Path.Combine(AgentPaths.ConfigDirectory, "recovery-history.json");
        public IAgentCredentials Credentials { get; } = new LinuxCredentials();
        public IAgentNetworkAccess Network { get; }
        public IWifiSwitcher? WifiSwitcher { get; }
        public string PasswordSaveFallbackMessage => "密钥环不可写，密码仅保留在当前后台进程。";
        public string MissingPasswordStatusText => "未配置密码或密钥环不可用／尚未解锁";

        public Task<(bool Success, string Error)> TryApplyAutoStartAsync(bool enabled, CancellationToken ct)
        {
            bool ok = LinuxAutoStart.TryApply(enabled, out string error);
            return Task.FromResult((ok, error));
        }
    }
}
