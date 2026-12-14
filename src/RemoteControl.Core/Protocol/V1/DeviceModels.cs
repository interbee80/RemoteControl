#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Сведения об устройстве ввода (только чтение — для диагностики и списка).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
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
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class DeviceStateDto
{
    public List<DeviceInfoDto> Keyboards { get; set; } = [];
    public List<DeviceInfoDto> Mice { get; set; } = [];
    public List<DeviceInfoDto> DisabledDevices { get; set; } = [];
    public List<string> LastErrors { get; set; } = [];
}
