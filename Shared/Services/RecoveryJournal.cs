using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SNNUAutoLogin.Services;

public enum RecoveryEventKind
{
    ExternalHealthChanged, PortalHealthChanged, ExternalRepairClaimed,
    ExternalDisconnectFailed, AuthenticationAttempted, AuthenticationSucceeded,
    GuardRecoveryRequested, WifiRecoveryRequested, MaintenanceChanged
}

public sealed record RecoveryEvent(DateTimeOffset At, RecoveryEventKind Kind, string Detail);

public sealed record RecoveryJournalSnapshot(
    DateTimeOffset? LastExternalRepairAt,
    DateTimeOffset? LastHealthyAt,
    IReadOnlyList<RecoveryEvent> Events,
    bool Persistent,
    bool PersistenceHealthy);

/// <summary>
/// 单一核心实例拥有的有界恢复日志。仅保存状态、动作及时间，不记录账号、密码、SSID 或门户响应。
/// </summary>
public sealed partial class RecoveryJournal
{
    private const int MaxEvents = 200;
    private const long MaxBytes = 512 * 1024;
    private static readonly TimeSpan HealthyCheckpoint = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly List<RecoveryEvent> _events = new();
    private DateTimeOffset? _lastExternalRepairAt;
    private DateTimeOffset? _lastHealthyAt;
    private bool _persistenceHealthy = true;
    private bool _loadHealthy = true;
    private ExternalHealthState? _externalState;
    private PortalHealthState? _portalState;
    private bool? _maintenance;

    private sealed class StoredState
    {
        public StoredState() { }
        [JsonRequired]
        public DateTimeOffset? LastExternalRepairAt { get; set; }
        [JsonRequired]
        public DateTimeOffset? LastHealthyAt { get; set; }
        [JsonRequired]
        public List<RecoveryEvent>? Events { get; set; }
    }

    [JsonSerializable(typeof(StoredState))]
    private sealed partial class JournalJsonContext : JsonSerializerContext { }

    public RecoveryJournal(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        if (_path is null) return;
        try
        {
            if (!File.Exists(_path)) return;
            if (new FileInfo(_path).Length > MaxBytes)
                throw new InvalidDataException("Recovery history exceeds limit.");
            var state = JsonSerializer.Deserialize(File.ReadAllText(_path), JournalJsonContext.Default.StoredState)
                ?? throw new InvalidDataException("Invalid recovery history.");
            if (state.Events is null || state.Events.Any(static e => e is null || e.Detail is null
                || e.Detail.Length > 160 || !Enum.IsDefined(e.Kind)))
                throw new InvalidDataException("Invalid recovery history events.");
            _lastExternalRepairAt = state.LastExternalRepairAt;
            _lastHealthyAt = state.LastHealthyAt;
            _events.AddRange(state.Events.TakeLast(MaxEvents));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException
                                   || ex is NotSupportedException || ex is InvalidDataException)
        {
            // 已有记录损坏时不能假装从未执行过恢复；自动断开应安全停止，人工连接仍可用。
            _loadHealthy = false;
            _persistenceHealthy = false;
        }
    }

    public RecoveryJournalSnapshot Snapshot(int limit = 20)
    {
        lock (_gate)
            return new(_lastExternalRepairAt, _lastHealthyAt,
                _events.TakeLast(Math.Clamp(limit, 0, MaxEvents)).ToArray(), _path is not null, _persistenceHealthy);
    }

    public bool TryClaimExternalRepair(DateTimeOffset now, TimeSpan cooldown)
    {
        lock (_gate)
        {
            if (!_loadHealthy || (_lastExternalRepairAt is { } last && (now < last || now - last < cooldown)))
                return false;
            var previous = _lastExternalRepairAt;
            var previousEvents = _events.ToArray();
            _lastExternalRepairAt = now;
            AppendLocked(new(now, RecoveryEventKind.ExternalRepairClaimed, "确认外网故障，申请恢复本机认证"));
            // 在执行断开之前落盘。不能持久化冷却约束时不执行破坏性自动恢复。
            if (PersistLocked()) return true;
            _lastExternalRepairAt = previous;
            _events.Clear();
            _events.AddRange(previousEvents);
            return false;
        }
    }

    public void ObserveExternal(DateTimeOffset now, ExternalHealthState state)
    {
        lock (_gate)
        {
            bool changed = _externalState != state;
            _externalState = state;
            bool checkpoint = state == ExternalHealthState.Reachable &&
                (_lastHealthyAt is not { } previous || (now >= previous && now - previous >= HealthyCheckpoint) || changed);
            if (checkpoint && (_lastHealthyAt is not { } lastHealthy || now >= lastHealthy))
                _lastHealthyAt = now;
            if (changed)
                AppendLocked(new(now, RecoveryEventKind.ExternalHealthChanged, state.ToString()));
            if (changed || checkpoint) PersistLocked();
        }
    }

    public void ObservePortal(DateTimeOffset now, PortalHealthState state)
    {
        lock (_gate)
        {
            if (_portalState == state) return;
            _portalState = state;
            AppendLocked(new(now, RecoveryEventKind.PortalHealthChanged, state.ToString()));
            PersistLocked();
        }
    }

    public void ObserveMaintenance(DateTimeOffset now, bool paused)
    {
        lock (_gate)
        {
            if (_maintenance == paused) return;
            _maintenance = paused;
            AppendLocked(new(now, RecoveryEventKind.MaintenanceChanged, paused ? "暂停自动恢复" : "自动恢复可用"));
            PersistLocked();
        }
    }

    public void Record(DateTimeOffset now, RecoveryEventKind kind, string detail)
    {
        lock (_gate)
        {
            // 只使用内部固定说明；相邻重复事件节流，防止日志在失败重试中快速膨胀。
            if (_events.LastOrDefault() is { } last && last.Kind == kind && last.Detail == detail
                && now >= last.At && now - last.At < TimeSpan.FromSeconds(5)) return;
            AppendLocked(new(now, kind, detail.Length <= 160 ? detail : detail[..160]));
            PersistLocked();
        }
    }

    private void AppendLocked(RecoveryEvent item)
    {
        _events.Add(item);
        if (_events.Count > MaxEvents) _events.RemoveRange(0, _events.Count - MaxEvents);
    }

    private bool PersistLocked()
    {
        if (_path is null) return true;
        if (!_loadHealthy) return false;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var state = new StoredState
            {
                LastExternalRepairAt = _lastExternalRepairAt,
                LastHealthyAt = _lastHealthyAt,
                Events = _events
            };
            File.WriteAllText(temp, JsonSerializer.Serialize(state, JournalJsonContext.Default.StoredState));
            File.Move(temp, _path, overwrite: true);
            _persistenceHealthy = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException
                                   || ex is NotSupportedException || ex is InvalidDataException)
        {
            _persistenceHealthy = false;
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
