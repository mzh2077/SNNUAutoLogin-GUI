using System.Runtime.InteropServices;
using System.Text;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// 登录项管理：在 ~/Library/LaunchAgents 下写一个 LaunchAgent plist，
/// 用 launchctl bootstrap / bootout 启停。只负责“登录后自动启动后台”，
/// 修改失败时由调用方回滚设置。
/// </summary>
internal static class LaunchAgentService
{
    private const string Label = "cn.edu.snnu.snnuautologin";
    private const string PlistName = Label + ".plist";

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern uint getuid();

    private static string PlistPath
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "LaunchAgents", PlistName);
        }
    }

    public static async Task<bool> SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS()) return false;

        string domain = $"gui/{getuid()}";
        string plist = PlistPath;
        string service = $"{domain}/{Label}";

        if (!enabled)
        {
            // 先删除 plist，再异步延迟 bootout，避免当前由 launchd 启动的 agent 在回包前自杀
            try { File.Delete(plist); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
                    await MacProcess.RunAsync("/bin/launchctl", ["bootout", service], CancellationToken.None, seconds: 8).ConfigureAwait(false);
                }
                catch { }
            }, CancellationToken.None);
            return true;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return false;
        if (executable.Contains("/AppTranslocation/", StringComparison.Ordinal)) return false;

        Directory.CreateDirectory(Path.GetDirectoryName(plist)!);
        string xml = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{{Label}}</string>
                <key>ProgramArguments</key>
                <array>
                    <string>{{System.Security.SecurityElement.Escape(executable)}}</string>
                    <string>agent</string>
                    <string>--autostart</string>
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <dict>
                    <key>SuccessfulExit</key>
                    <false/>
                </dict>
                <key>ThrottleInterval</key>
                <integer>15</integer>
                <key>ProcessType</key>
                <string>Background</string>
                <key>StandardOutPath</key>
                <string>{{System.Security.SecurityElement.Escape(MacPaths.LogPath)}}</string>
                <key>StandardErrorPath</key>
                <string>{{System.Security.SecurityElement.Escape(MacPaths.LogPath)}}</string>
            </dict>
            </plist>
            """;
        try { await File.WriteAllTextAsync(plist, xml, new UTF8Encoding(false), ct); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }

        // 仅写入 LaunchAgent plist（下次登录自动生效）；不在当前 agent 运行时强行 bootstrap，
        // 避免新拉起的 launchd 实例与当前进程争抢 agent.lock。
        return true;
    }
}
