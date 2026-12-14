#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Способы входа, которые понимает сервер. Все три — без сертификатов.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class AuthModes
{
    /// <summary>Пароль сервера, заданный при установке (или сгенерированный установщиком).</summary>
    public const string ServerPassword = "server-password";

    /// <summary>Файл-ключ: произвольные байты 32…256, копия файла лежит в папке keys сервера.</summary>
    public const string KeyFile = "keyfile";

    /// <summary>Учётная запись Windows на сервере, входящая в группу «Администраторы».</summary>
    public const string WindowsAccount = "windows";

    public static readonly string[] All = [ServerPassword, KeyFile, WindowsAccount];
}

/// <summary>
/// Права сеанса. Выдаются сервером при успешной аутентификации
/// и зависят от политики (файл-ключ) или роли пользователя.
/// </summary>
[Flags]
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum Permissions
{
    None = 0,
    View = 1 << 0,
    Control = 1 << 1,
    Clipboard = 1 << 2,
    AudioListen = 1 << 3,
    AudioTalk = 1 << 4,

    /// <summary>Бит 5 оставлен свободным: раньше означал управление устройствами.</summary>
    Power = 1 << 6,
    SendSas = 1 << 7,
    ManagePeers = 1 << 8,

    /// <summary>Отправка пакета обновления сервера.</summary>
    Update = 1 << 9,

    Observer = View | Clipboard,
    Operator = View | Control | Clipboard | AudioListen | AudioTalk | SendSas,
    Full = View | Control | Clipboard | AudioListen | AudioTalk | Power | SendSas | ManagePeers | Update,
}

/// <summary>Запрос клиента на подключение.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class ClientHelloDto
{
    public int ProtocolVersion { get; set; } = RcJson.ProtocolVersion;
    public string ClientName { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string AuthMode { get; set; } = AuthModes.ServerPassword;

    /// <summary>Пароль сервера (режим «пароль») или пароль учётной записи ПК (режим «учётная запись»).</summary>
    public string? Password { get; set; }

    /// <summary>Логин учётной записи Windows на сервере (режим «учётная запись»).</summary>
    public string? UserName { get; set; }

    /// <summary>Содержимое выбранного файла-ключа в base64 (режим «файл-ключ»).</summary>
    public string? KeyFileBytesBase64 { get; set; }

    public PermissionSet? RequestedPermissions { get; set; }
    public bool WantsSystemAudio { get; set; }
    public bool WantsMicrophone { get; set; }
    public string? ClientVersion { get; set; }
    public string? OsVersion { get; set; }
}

/// <summary>Сериализуемый набор прав (для .rckey и конфигурации).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class PermissionSet
{
    public Permissions Permissions { get; set; } = Permissions.Operator;

    public PermissionSet()
    {
    }

    public PermissionSet(Permissions permissions) => Permissions = permissions;

    public bool Has(Permissions required) => (Permissions & required) == required;
}

/// <summary>Ответ сервера на подключение.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class ServerHelloDto
{
    public int ProtocolVersion { get; set; } = RcJson.ProtocolVersion;
    public bool Accepted { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorText { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string ServerVersion { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public Permissions Permissions { get; set; }
    public int RemoteSessionId { get; set; } = -1;
    public string? ConsoleUser { get; set; }
    public string? ControllerClientId { get; set; }
    public bool HasController { get; set; }
    public ScreenInfoDto? Screen { get; set; }
    public QualityProfileDto? Quality { get; set; }
    public AudioOptionsDto? Audio { get; set; }
    public DeviceStateDto? Devices { get; set; }

    /// <summary>Способы входа, разрешённые политикой сервера.</summary>
    public List<string> AllowedAuthModes { get; set; } = [];

    public string? ServerTimeUtc { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RpcRequestDto
{
    public int Id { get; set; }
    public string Method { get; set; } = string.Empty;
    public System.Text.Json.JsonElement? Payload { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RpcResponseDto
{
    public int Id { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public System.Text.Json.JsonElement? Payload { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RpcEventDto
{
    public string Name { get; set; } = string.Empty;
    public System.Text.Json.JsonElement? Payload { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class DisconnectDto
{
    public string Code { get; set; } = DisconnectCodes.Normal;
    public string? Reason { get; set; }
    public bool RetryAllowed { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class PingDto
{
    public long Ticks { get; set; }
    public long UtcUnixMs { get; set; }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class NotificationDto
{
    public string Level { get; set; } = "info";
    public string Text { get; set; } = string.Empty;
    public bool Sticky { get; set; }
}
