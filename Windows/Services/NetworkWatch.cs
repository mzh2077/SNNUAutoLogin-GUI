using System;
using System.Net.NetworkInformation;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 网络状态监听：Wi-Fi 连上/断开、换网、从休眠唤醒后地址变化时，
/// 立刻叫醒巡检逻辑重试一次，而不是傻等到下一个轮询周期。
/// 事件在后台线程触发，统一切回 UI 线程并做去抖（同一波变化只触发一次）。
/// </summary>
public sealed class NetworkWatch : IDisposable
{
    private const int DebounceMs = 1500;

    private readonly DispatcherQueue _dispatcher;
    private readonly Action _onChanged;

    private DispatcherQueueTimer? _debounce;   // 复用同一个定时器，避免每次网络变化都新建一个
    private int _cooldown;      // 1 = 去抖窗口内
    private int _pending;       // 1 = 冷却窗口内又收到新事件（如 DHCP 完成），窗口结束补触发一次
    private bool _started;
    private bool _disposed;

    public NetworkWatch(DispatcherQueue dispatcher, Action onChanged)
    {
        _dispatcher = dispatcher;
        _onChanged = onChanged;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
        }
        catch
        {
            // 某些受限环境不支持这些事件，退化为纯轮询即可
        }
    }

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Schedule();

    private void OnAddressChanged(object? sender, EventArgs e) => Schedule();

    private void Schedule()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _cooldown, 1) == 1)
        {
            Interlocked.Exchange(ref _pending, 1);
            return;
        }

        if (!_dispatcher.TryEnqueue(TriggerAndArmCooldown))
        {
            Volatile.Write(ref _cooldown, 0);
        }
    }

    private void TriggerAndArmCooldown()
    {
        if (_disposed) return;

        try { _onChanged(); }
        catch { }
        finally
        {
            // 去抖窗口结束后才允许下一次触发（定时器跑在 UI 线程，无需加锁）
            var t = _debounce;
            if (t is null)
            {
                t = _dispatcher.CreateTimer();
                t.Interval = TimeSpan.FromMilliseconds(DebounceMs);
                t.IsRepeating = false;
                t.Tick += OnDebounceTick;
                _debounce = t;
            }

            t.Stop();
            t.Start();
        }
    }

    private void OnDebounceTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        Volatile.Write(ref _cooldown, 0);
        if (Interlocked.Exchange(ref _pending, 0) == 1 && !_disposed)
        {
            if (Interlocked.CompareExchange(ref _cooldown, 1, 0) == 0)
            {
                TriggerAndArmCooldown();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _debounce?.Stop(); } catch { }
        _debounce = null;

        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        }
        catch { }
    }
}
