using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.AgentHost;

/// <summary>走 Unix 域套接字发给后台的请求，Linux 与 macOS 共用同一套协议。</summary>
public sealed record AgentRequest(string Command)
{
    public AppSettings? Settings { get; init; }
    public Guid SettingsVersion { get; init; }
    public string? RuleId { get; init; }
    public string? Password { get; init; }
    public bool Save { get; init; }
    public string? Code { get; init; }
    public string? Device { get; init; }
}

public sealed record DeviceView(
    string Id,
    string Name,
    string Ip,
    string Mac,
    string LoginTime,
    bool IsCurrent,
    bool CanForceOffline,
    string Status);

public sealed record AgentStatus(
    ConnState State,
    string Detail,
    string EffectiveRule,
    NetworkAccessInfo Network,
    int NetworkVersion,
    int Port,
    DeviceGuardStatus Guard,
    bool AwaitingCaptcha,
    bool CanAuthenticate,
    string CredentialStatus,
    WifiFailoverStatus? Failover = null,
    PortalHealthState? PortalHealth = null,
    ExternalHealthSnapshot? ExternalHealth = null,
    string? HealthDetail = null,
    RecoveryJournalSnapshot? RecoveryHistory = null);

public sealed record AgentReply(bool Success, string Message = "")
{
    public AgentStatus? Status { get; init; }
    public AppSettings? Settings { get; init; }
    public Guid SettingsVersion { get; init; }
    public DeviceView[]? Devices { get; init; }
    public byte[]? Captcha { get; init; }
    public ProbeResult? Probe { get; init; }
}

/// <summary>长度前缀 JSON 帧读写与 Unix 域套接字客户端传输。</summary>
public static class AgentFrameCodec
{
    public const int MaxMessageBytes = 1_048_576;

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 24
    };

    public static async Task<AgentReply> SendAsync(
        string socketPath,
        AgentRequest request,
        string unavailableMessage,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(80));
        using var socket = await ConnectAsync(socketPath, unavailableMessage, timeout.Token).ConfigureAwait(false);
        using var stream = new NetworkStream(socket);
        await WriteAsync(stream, request, timeout.Token).ConfigureAwait(false);
        return await ReadAsync<AgentReply>(stream, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<Socket> ConnectAsync(string socketPath, string unavailableMessage, CancellationToken ct)
    {
        var address = new UnixDomainSocketEndPoint(socketPath);
        for (int attempt = 0; ; attempt++)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(address, ct).ConfigureAwait(false);
                return socket;
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                if (attempt == 7)
                    throw new InvalidOperationException(unavailableMessage, ex);
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (data.Length > MaxMessageBytes) throw new IOException("消息过大");
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        await stream.WriteAsync(length, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length is <= 0 or > MaxMessageBytes) throw new IOException("消息长度无效");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data, Json) ?? throw new IOException("消息为空");
    }
}
