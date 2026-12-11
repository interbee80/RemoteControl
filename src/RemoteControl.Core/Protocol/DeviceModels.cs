namespace RemoteControl.Core.Protocol;

/// <summary>Состояние аппаратной мыши/клавиатуры.</summary>
public sealed class DeviceInfoDto
{
    public string InstanceId { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>"keyboard" или "mouse".</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>GUID класса устройств (для отладки и точной фильтрации).</summary>
    public string? ClassGuid { get; set; }

    public bool Present { get; set; } = true;
    public bool Disabled { get; set; }
    public int ProblemCode { get; set; }
    public string? Enumerator { get; set; }
    public string? Location { get; set; }

    public override string ToString() => $"{Description} [{InstanceId}]{(Disabled ? " (отключено)" : string.Empty)}";
}

/// <summary>Команда управления аппаратными устройствами.</summary>
public sealed class DeviceCommandDto
{
    /// <summary>true — отключить, false — включить.</summary>
    public bool Disable { get; set; }

    public bool Keyboards { get; set; } = true;
    public bool Mice { get; set; } = true;

    /// <summary>Конкретные InstanceId (пусто — все устройства выбранных классов).</summary>
    public List<string> DeviceIds { get; set; } = [];

    /// <summary>Через сколько секунд автоматически вернуть управление (0 — при завершении сеанса).</summary>
    public int AutoRestoreSeconds { get; set; }

    /// <summary>Подтверждение рисков на стороне клиента (обязательно).</summary>
    public bool Confirmed { get; set; }
}

/// <summary>Текущее состояние блокировки устройств.</summary>
public sealed class DeviceStateDto
{
    public bool KeyboardDisabled { get; set; }
    public bool MouseDisabled { get; set; }
    public bool AnyDisabled { get; set; }
    public string? LockedByClientId { get; set; }
    public string? LockedByClientName { get; set; }
    public DateTime? LockedAtUtc { get; set; }
    public int AutoRestoreSeconds { get; set; }
    public List<DeviceInfoDto> Keyboards { get; set; } = [];
    public List<DeviceInfoDto> Mice { get; set; } = [];
    public List<DeviceInfoDto> DisabledDevices { get; set; } = [];
    public List<string> LastErrors { get; set; } = [];
}
