using System.Text.Json;
using SNNUAutoLogin.AgentHost;

namespace SNNUAutoLogin.Mac;

public static class MacPaths
{
    /// <summary>
    /// 配置和运行目录。macOS 惯例放在 ~/Library/Application Support 下；
    /// 套接字也放这里，路径通常远短于 sun_path 的 104 字节上限。
    /// </summary>
    public static string AppDirectory
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("SNNUAUTOLOGIN_HOME");
            if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathRooted(overridden))
                return overridden;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "SNNUAutoLogin");
        }
    }

    public static string ConfigDirectory => AppDirectory;

    public static string SocketPath => Path.Combine(AppDirectory, "agent.sock");

    public static string LogPath => Path.Combine(AppDirectory, "agent.log");
}

public static class AgentClient
{
    public static JsonSerializerOptions Json => AgentFrameCodec.Json;

    public static Task<AgentReply> SendAsync(AgentRequest request, CancellationToken cancellationToken = default) =>
        AgentFrameCodec.SendAsync(
            MacPaths.SocketPath,
            request,
            "后台进程未运行，请重新打开应用或检查登录项。",
            cancellationToken);

    public static Task WriteAsync<T>(Stream stream, T message, CancellationToken ct) =>
        AgentFrameCodec.WriteAsync(stream, message, ct);

    public static Task<T> ReadAsync<T>(Stream stream, CancellationToken ct) =>
        AgentFrameCodec.ReadAsync<T>(stream, ct);
}
