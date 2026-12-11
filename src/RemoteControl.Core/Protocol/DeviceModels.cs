namespace RemoteControl.Core.Protocol;

/// <summary>Сведения об устройстве ввода (только чтение — для диагностики и списка).</summary>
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

/// <summary>
/// Состояние устройств ввода. Только сведения: приложение их не отключает —
/// аппаратная блокировка мыши и клавиатуры из проекта убрана как слишком опасная.
/// </summary>
public sealed class DeviceStateDto
{
    public List<DeviceInfoDto> Keyboards { get; set; } = [];
    public List<DeviceInfoDto> Mice { get; set; } = [];
    public List<DeviceInfoDto> DisabledDevices { get; set; } = [];
    public List<string> LastErrors { get; set; } = [];
}
