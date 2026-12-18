using System.Runtime.Versioning;
using System.Text;

namespace SNNUAutoLogin.Linux;

/// <summary>
/// 开机自动启动：写入 XDG autostart 目录下的 desktop 文件，而不是启用 systemd 用户服务。
/// 文件名为 application_id，与桌面端一致。
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxAutoStart
{
    public const string FileName = "cn.edu.snnu.SNNUAutoLogin.desktop";

    public static string FilePath()
    {
        string? configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string baseDir = !string.IsNullOrWhiteSpace(configHome) && Path.IsPathRooted(configHome)
            ? configHome
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "autostart", FileName);
    }

    public static bool TryApply(bool enabled, out string error)
    {
        error = "";
        string path = FilePath();
        try
        {
            if (!enabled)
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, BuildEntry(), new UTF8Encoding(false));
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = "无法更新开机自动启动文件：" + path;
            return false;
        }
    }

    private static string BuildEntry()
    {
        string exec = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(exec)) exec = "snnuautologin";
        var builder = new StringBuilder();
        builder.Append("[Desktop Entry]\n");
        builder.Append("Type=Application\n");
        builder.Append("Name=SNNU Campus Network\n");
        builder.Append("Name[zh_CN]=SNNU 校园网助手\n");
        builder.Append("Comment=SNNU campus network auto login\n");
        builder.Append("Exec=\"").Append(EscapeExec(exec)).Append("\" agent --autostart\n");
        builder.Append("Terminal=false\n");
        builder.Append("NoDisplay=true\n");
        builder.Append("X-GNOME-Autostart-enabled=true\n");
        return builder.ToString();
    }

    private static string EscapeExec(string value) => value
        .Replace("%", "%%")
        .Replace("\\", "\\\\")
        .Replace("\"", "\\\"")
        .Replace("`", "\\`")
        .Replace("$", "\\$");
}
