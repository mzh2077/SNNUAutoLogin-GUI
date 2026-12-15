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
            await MacProcess.RunAsync("launchctl", ["bootout", service], ct, seconds: 8);
            try { File.Delete(plist); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            return true;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return false;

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
                </array>
                <key>RunAtLoad</key>
                <true/>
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

        await MacProcess.RunAsync("launchctl", ["bootout", service], ct, seconds: 8);
        var bootstrap = await MacProcess.RunAsync("launchctl", ["bootstrap", domain, plist], ct, seconds: 8);
        if (bootstrap is null)
        {
            try { File.Delete(plist); } catch (IOException) { }
            return false;
        }
        return true;
    }
}
