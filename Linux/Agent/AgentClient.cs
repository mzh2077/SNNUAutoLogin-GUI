using System.Text.Json;
using SNNUAutoLogin.AgentHost;

namespace SNNUAutoLogin.Linux;

public static class AgentPaths
{
    public static string RuntimeDirectory
    {
        get
        {
            string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrWhiteSpace(runtimeDir) || !Path.IsPathRooted(runtimeDir))
                throw new InvalidOperationException("缺少 XDG_RUNTIME_DIR，请在正常的 Linux 用户会话运行。");
            return Path.Combine(runtimeDir, "snnuautologin");
        }
    }

    public static string SocketPath => Path.Combine(RuntimeDirectory, "agent.sock");

    public static string ConfigDirectory
    {
        get
        {
            string? configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string baseDir = !string.IsNullOrWhiteSpace(configHome) && Path.IsPathRooted(configHome)
                ? configHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(baseDir, "snnuautologin");
        }
    }
}

public static class AgentClient
{
    public static JsonSerializerOptions Json => AgentFrameCodec.Json;

    public static Task<AgentReply> SendAsync(AgentRequest request, CancellationToken cancellationToken = default) =>
        AgentFrameCodec.SendAsync(
            AgentPaths.SocketPath,
            request,
            "后台进程未运行。请启动 snnuautologin.service 或运行 snnuautologin agent。",
            cancellationToken);

    public static Task WriteAsync<T>(Stream stream, T message, CancellationToken ct) =>
        AgentFrameCodec.WriteAsync(stream, message, ct);

    public static Task<T> ReadAsync<T>(Stream stream, CancellationToken ct) =>
        AgentFrameCodec.ReadAsync<T>(stream, ct);
}
