namespace RemoteControl.Core.Protocol;

/// <summary>Режимы аутентификации, которые понимает сервер.</summary>
public static class AuthModes
{
    /// <summary>Клиент предъявляет клиентский сертификат из файла-ключа .rckey.</summary>
    public const string KeyFile = "keyfile";

    /// <summary>Клиент предъявляет логин/пароль (PBKDF2-хеш на сервере).</summary>
    public const string Password = "password";
}

/// <summary>
/// Права сеанса. Выдаются сервером при успешной аутентификации
/// и зависят от политики (файл-ключ) или роли пользователя.
/// </summary>
[Flags]
public enum Permissions
{
    None = 0,
    View = 1 << 0,
    Control = 1 << 1,
    Clipboard = 1 << 2,
    AudioListen = 1 << 3,
    AudioTalk = 1 << 4,
    Devices = 1 << 5,
    Power = 1 << 6,
    SendSas = 1 << 7,
    ManagePeers = 1 << 8,

    Observer = View | Clipboard,
    Operator = View | Control | Clipboard | AudioListen | AudioTalk | SendSas,
    Full = View | Control | Clipboard | AudioListen | AudioTalk | Devices | Power | SendSas | ManagePeers,
}

/// <summary>Запрос клиента на подключение.</summary>
public sealed class ClientHelloDto
{
    public int ProtocolVersion { get; set; } = RcJson.ProtocolVersion;
    public string ClientName { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string AuthMode { get; set; } = AuthModes.KeyFile;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? ClientCertThumbprint { get; set; }
    public PermissionSet? RequestedPermissions { get; set; }
    public bool WantsSystemAudio { get; set; }
    public bool WantsMicrophone { get; set; }
    public string? ClientVersion { get; set; }
    public string? OsVersion { get; set; }
    public string? KeyId { get; set; }
    public string? Comment { get; set; }
}

/// <summary>Сериализуемый набор прав (для .rckey и конфигурации).</summary>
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
    public string ServerCertThumbprint { get; set; } = string.Empty;
    public Permissions Permissions { get; set; }
    public int RemoteSessionId { get; set; } = -1;
    public string? ConsoleUser { get; set; }
    public string? ControllerClientId { get; set; }
    public bool HasController { get; set; }
    public ScreenInfoDto? Screen { get; set; }
    public QualityProfileDto? Quality { get; set; }
    public AudioOptionsDto? Audio { get; set; }
    public DeviceStateDto? Devices { get; set; }
    public bool PasswordAuthAllowed { get; set; }
    public string? ServerTimeUtc { get; set; }
}

public sealed class RpcRequestDto
{
    public int Id { get; set; }
    public string Method { get; set; } = string.Empty;
    public System.Text.Json.JsonElement? Payload { get; set; }
}

public sealed class RpcResponseDto
{
    public int Id { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public System.Text.Json.JsonElement? Payload { get; set; }
}

public sealed class RpcEventDto
{
    public string Name { get; set; } = string.Empty;
    public System.Text.Json.JsonElement? Payload { get; set; }
}

public sealed class DisconnectDto
{
    public string Code { get; set; } = DisconnectCodes.Normal;
    public string? Reason { get; set; }
    public bool RetryAllowed { get; set; }
}

public sealed class PingDto
{
    public long Ticks { get; set; }
    public long UtcUnixMs { get; set; }
}

public sealed class NotificationDto
{
    public string Level { get; set; } = "info";
    public string Text { get; set; } = string.Empty;
    public bool Sticky { get; set; }
}
