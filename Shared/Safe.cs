using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 统一处理「尽力而为」的异常边界与即发即弃异步任务，避免静默吞异常或 async void 导致进程崩溃。
/// 始终放行 <see cref="OperationCanceledException"/>，防止误吞取消信号。
/// </summary>
public static class Safe
{
    public static void Try(Action action, Action<Exception>? onError = null, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Report(ex, onError, context);
        }
    }

    public static T Try<T>(Func<T> func, T fallback, Action<Exception>? onError = null, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(func);
        try
        {
            return func();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Report(ex, onError, context);
            return fallback;
        }
    }

    /// <summary>
    /// 观察即发即弃任务的异常，替代裸露的 async void 或丢弃任务。
    /// </summary>
    public static void FireAndForget(Task task, Action<Exception>? onError = null, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompletedSuccessfully) return;

        _ = ObserveAsync(task, onError, context);
    }

    public static void FireAndForget(Func<Task> action, Action<Exception>? onError = null, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            FireAndForget(action(), onError, context);
        }
        catch (OperationCanceledException)
        {
            // 取消属于正常控制流，不记为错误
        }
        catch (Exception ex)
        {
            Report(ex, onError, context);
        }
    }

    private static async Task ObserveAsync(Task task, Action<Exception>? onError, string? context)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消属于正常控制流
        }
        catch (Exception ex)
        {
            Report(ex, onError, context);
        }
    }

    private static void Report(Exception ex, Action<Exception>? onError, string? context)
    {
        if (onError is not null)
        {
            try
            {
                onError(ex);
                return;
            }
            catch (Exception reportEx)
            {
                Debug.WriteLine($"[Safe] error reporter failed ({context ?? "unknown"}): {reportEx}");
            }
        }

        Debug.WriteLine($"[Safe] {context ?? "suppressed"}: {ex.GetType().Name}: {ex.Message}");
    }
}
