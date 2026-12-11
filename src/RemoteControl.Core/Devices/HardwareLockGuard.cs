using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Util;

namespace RemoteControl.Core.Devices;

/// <summary>Состояние блокировки, сохраняемое на диск для восстановления после сбоя.</summary>
public sealed class HardwareLockState
{
    public bool Active { get; set; }
    public bool Keyboards { get; set; }
    public bool Mice { get; set; }
    public List<string> DeviceIds { get; set; } = [];
    public string? LockedBy { get; set; }
    public string? LockedAtUtc { get; set; }
    public int AutoRestoreSeconds { get; set; }
}

/// <summary>
/// Сторож аппаратной блокировки мыши и клавиатуры.
/// Главное правило: устройства НИКОГДА не остаются отключёнными после завершения сеанса.
/// Восстановление выполняется при:
///   • отключении последнего управляющего клиента;
///   • истечении таймера авто-восстановления;
///   • остановке службы;
///   • старте службы, если на диске остался незакрытый замок (сбой/перезагрузка).
/// </summary>
public sealed class HardwareLockGuard : IDisposable
{
    private readonly DeviceController _controller = new();
    private readonly string _stateFile;
    private readonly object _gate = new();
    private readonly System.Threading.Timer _watchdog;

    private HardwareLockState _state = new();
    private bool _disposed;

    public HardwareLockGuard(string? stateFilePath = null)
    {
        _stateFile = stateFilePath ?? Path.Combine(RcPaths.ServerRoot, "device-lock.json");
        _watchdog = new System.Threading.Timer(_ => OnWatchdog(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public event Action<DeviceStateDto, string>? StateChanged;

    public HardwareLockState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public DeviceStateDto GetState()
    {
        var state = State;
        var dto = _controller.GetState(state.Active ? state.DeviceIds : null);
        dto.LockedByClientName = state.LockedBy;
        dto.LockedAtUtc = DateTime.TryParse(state.LockedAtUtc, out var at) ? at.ToLocalTime() : null;
        dto.AutoRestoreSeconds = state.AutoRestoreSeconds;
        dto.KeyboardDisabled = state.Active && state.Keyboards;
        dto.MouseDisabled = state.Active && state.Mice;
        dto.AnyDisabled = state.Active;
        return dto;
    }

    /// <summary>Загрузить состояние с диска; если замок остался активным — немедленно снять его.</summary>
    public void RecoverOnStartup()
    {
        var state = LoadState();
        if (state is { Active: true })
        {
            Log.Warn($"Обнаружен незакрытый замок устройств ({state.LockedBy}, {state.LockedAtUtc}). " +
                     "Возвращаю мышь и клавиатуру.", nameof(HardwareLockGuard));
            var (success, errors) = _controller.Restore(state.DeviceIds);
            if (!success)
            {
                foreach (var error in errors)
                {
                    Log.Error($"Восстановление при старте: {error}", nameof(HardwareLockGuard));
                }
            }

            state.Active = false;
            SaveState(state);
        }

        lock (_gate)
        {
            _state = state ?? new HardwareLockState();
        }
    }

    /// <summary>Отключить устройства. Возвращает ошибки, если что-то не получилось.</summary>
    public (bool Success, List<string> Errors, DeviceStateDto State) Lock(bool keyboards, bool mice,
        IEnumerable<string>? deviceIds, int autoRestoreSeconds, string lockedBy)
    {
        var ids = deviceIds?.ToList() ?? [];
        var (success, errors, affected) = _controller.SetEnabled(false, keyboards, mice, ids);

        var state = new HardwareLockState
        {
            Active = affected.Count > 0,
            Keyboards = keyboards,
            Mice = mice,
            DeviceIds = affected,
            LockedBy = lockedBy,
            LockedAtUtc = DateTime.UtcNow.ToString("O"),
            AutoRestoreSeconds = Math.Max(0, autoRestoreSeconds),
        };

        lock (_gate)
        {
            _state = state;
        }

        SaveState(state);

        if (state.Active && state.AutoRestoreSeconds > 0)
        {
            _watchdog.Change(TimeSpan.FromSeconds(state.AutoRestoreSeconds), Timeout.InfiniteTimeSpan);
            Log.Info($"Устройства отключены. Авто-восстановление через {state.AutoRestoreSeconds} с.",
                nameof(HardwareLockGuard));
        }
        else if (state.Active)
        {
            _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            Log.Info("Устройства отключены. Восстановление — при завершении сеанса.", nameof(HardwareLockGuard));
        }

        var dto = GetState();
        RaiseChanged(dto, success ? "Устройства отключены" : "Часть устройств отключить не удалось");
        return (success, errors, dto);
    }

    /// <summary>Вернуть устройства в рабочее состояние.</summary>
    public (bool Success, List<string> Errors, DeviceStateDto State) Release(string reason)
    {
        HardwareLockState state;
        lock (_gate)
        {
            state = _state;
            if (!state.Active)
            {
                return (true, [], GetState());
            }
        }

        _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
        var ids = state.DeviceIds.Count > 0 ? state.DeviceIds : _controller.Enumerate().Select(d => d.InstanceId).ToList();
        var (success, errors) = _controller.Restore(ids);

        var newState = new HardwareLockState();
        lock (_gate)
        {
            _state = newState;
        }

        SaveState(newState);
        Log.Info($"Устройства восстановлены ({reason}){(success ? string.Empty : ", есть ошибки")}.",
            nameof(HardwareLockGuard));
        foreach (var error in errors)
        {
            Log.Error($"Восстановление устройств: {error}", nameof(HardwareLockGuard));
        }

        var dto = GetState();
        RaiseChanged(dto, "Устройства включены: " + reason);
        return (success, errors, dto);
    }

    /// <summary>Снять замок, если он был установлен указанным клиентом.</summary>
    public bool ReleaseIfOwner(string? clientId, string reason)
    {
        var state = State;
        if (!state.Active)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(clientId) &&
            !string.IsNullOrEmpty(state.LockedBy) &&
            !string.Equals(state.LockedBy, clientId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Release(reason);
        return true;
    }

    private void OnWatchdog()
    {
        try
        {
            var state = State;
            if (state.Active)
            {
                Release("истёк таймер авто-восстановления");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Сторож устройств: {ex.Message}", nameof(HardwareLockGuard));
        }
    }

    private void RaiseChanged(DeviceStateDto state, string reason)
    {
        try
        {
            StateChanged?.Invoke(state, reason);
        }
        catch (Exception ex)
        {
            Log.Debug($"Обработчик StateChanged: {ex.Message}", nameof(HardwareLockGuard));
        }
    }

    private HardwareLockState? LoadState()
    {
        try
        {
            if (!File.Exists(_stateFile))
            {
                return null;
            }

            var json = File.ReadAllText(_stateFile);
            return JsonSerializer.Deserialize<HardwareLockState>(json, RcJson.Options);
        }
        catch (Exception ex)
        {
            Log.Debug($"Не удалось прочитать состояние блокировки: {ex.Message}", nameof(HardwareLockGuard));
            return null;
        }
    }

    private void SaveState(HardwareLockState state)
    {
        try
        {
            RcPaths.EnsureDirectory(Path.GetDirectoryName(_stateFile) ?? ".");
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(state, RcJson.Options));
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось сохранить состояние блокировки: {ex.Message}", nameof(HardwareLockGuard));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watchdog.Dispose();
        try
        {
            if (State.Active)
            {
                Release("остановка службы");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось восстановить устройства при остановке: {ex.Message}", nameof(HardwareLockGuard));
        }
    }
}
