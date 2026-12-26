using System.Runtime.InteropServices;
using System.Text.Json;
using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Mac;

var arguments = args;
if (arguments.Length > 0 && arguments[0] is "--version" or "-v")
{
    Console.WriteLine("snnuautologin " + typeof(MacAgent).Assembly.GetName().Version?.ToString(3));
    return 0;
}

if (arguments.Length == 0 || arguments[0] is "help" or "--help" or "-h")
{
    Console.WriteLine("""
        snnuautologin agent          启动 macOS 后台服务（界面会自动拉起）
        snnuautologin status [--json]
        snnuautologin --version
        """);
    return 0;
}

if (!OperatingSystem.IsMacOS())
{
    Console.Error.WriteLine("该程序仅支持 macOS。");
    return 2;
}

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    shutdown.Cancel();
});

try
{
    if (arguments[0] == "agent")
    {
        await using var agent = new MacAgent(arguments.Contains("--autostart"));
        await agent.RunAsync(shutdown.Token);
        return 0;
    }

    if (arguments[0] == "status")
    {
        bool json = arguments.Contains("--json");
        var reply = await AgentClient.SendAsync(new AgentRequest("status"), shutdown.Token);
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(reply, AgentClient.Json));
        }
        else if (reply.Status is { } status)
        {
            Console.WriteLine($"{status.State}  {status.Detail}");
            Console.WriteLine($"接入：{status.Network.Kind} {status.Network.Ssid}".Trim());
            Console.WriteLine($"生效规则：{status.EffectiveRule}，端口 {status.Port}");
            Console.WriteLine($"凭据：{status.CredentialStatus}");
        }
        return reply.Success ? 0 : 3;
    }

    Console.Error.WriteLine("未知命令，运行 snnuautologin --help 查看用法。");
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("操作已取消或等待后台响应超时。");
    return 2;
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                               or ArgumentException or JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
