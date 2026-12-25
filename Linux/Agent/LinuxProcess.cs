using System.Diagnostics;

namespace SNNUAutoLogin.Linux;

internal static class LinuxProcess
{
    public static ProcessStartInfo StartInfo(string command, params string[] args)
    {
        var info = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment["LC_ALL"] = "C.UTF-8";
        info.Environment.Remove("LANGUAGE");
        foreach (var argument in args) info.ArgumentList.Add(argument);
        return info;
    }

    public static async Task<string?> RunAsync(string command, string[] args, CancellationToken cancellation,
        string? input = null, int seconds = 5)
    {
        var result = await RunWithExitCodeAsync(command, args, cancellation, input, seconds);
        return result is { ExitCode: 0 } ? result.Value.Output : null;
    }

    public static async Task<(int ExitCode, string Output)?> RunWithExitCodeAsync(
        string command, string[] args, CancellationToken cancellation,
        string? input = null, int seconds = 5)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var info = StartInfo(command, args);
        info.RedirectStandardInput = input is not null;
        Process? process;
        try { process = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using (process)
        {
            if (process is null) return null;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                if (input is not null)
                {
                    try
                    {
                        await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                        process.StandardInput.Close();
                    }
                    catch (IOException)
                    {
                        // 子进程提前退出（EPIPE）时交给 WaitForExitAsync 与退出码判定，不向上抛异常
                    }
                }
                await process.WaitForExitAsync(timeout.Token);
                await error;
                return (process.ExitCode, (await output).TrimEnd('\r', '\n'));
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
            finally
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
    }
}
