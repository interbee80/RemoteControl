#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>
/// Типы сообщений протокола RemoteControl v1.
/// Кадр на проводе: [1 байт версия][1 байт флаги][2 байта тип (LE)][4 байта длина (LE)][payload].
/// </summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum MessageType : ushort
{
    None = 0x0000,

    // --- рукопожатие и служебное (JSON) ---
    ClientHello = 0x0001,
    ServerHello = 0x0002,
    Ping = 0x0004,
    Pong = 0x0005,
    Disconnect = 0x0006,

    /// <summary>JSON { id, method, payload } — клиент вызывает сервер.</summary>
    Request = 0x0010,

    /// <summary>JSON { id, ok, error, payload } — ответ сервера.</summary>
    Response = 0x0011,

    /// <summary>JSON { name, payload } — асинхронный push сервера клиенту.</summary>
    Event = 0x0012,

    // --- «горячие» потоки (бинарные) ---
    VideoFrame = 0x0021,
    InputEvent = 0x0030,
    AudioFrame = 0x0050,

    /// <summary>
    /// Пакет автообновления сервера: payload — zip целиком, манифест с версией и
    /// контрольными суммами файлов лежит внутри архива (update.json).
    /// </summary>
    UpdatePackage = 0x0060,
}

/// <summary>Флаги кадра.</summary>
[Flags]
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum FrameFlags : byte
{
    None = 0,

    /// <summary>Payload сжат (DEFLATE). Зарезервировано, кодеки сжимают сами.</summary>
    Compressed = 0x01,

    /// <summary>Последний кадр в серии (для видеопотока не используется).</summary>
    Final = 0x02,
}

/// <summary>Имена методов RPC (Request/Response) и событий (Event).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class RpcMethods
{
    // --- видео и качество картинки ---
    public const string VideoGetScreenInfo = "video.screenInfo";
    public const string VideoSetQuality = "video.setQuality";
    public const string VideoGetQuality = "video.getQuality";
    public const string VideoRequestKeyframe = "video.keyframe";
    public const string VideoSetMonitor = "video.setMonitor";

    // --- управление сеансом ---
    public const string SessionGetInfo = "session.info";
    public const string SessionLockWorkstation = "session.lock";
    public const string SessionSendSas = "session.sendSas";       // Ctrl+Alt+Del
    public const string SessionSendCadAsInput = "session.cadInput"; // попытка SendInput-эмуляции
    public const string SessionLogoff = "session.logoff";
    public const string SessionReboot = "session.reboot";
    public const string SessionShutdown = "session.shutdown";

    // --- контроль доступа между администраторами ---
    public const string ControlRequestLease = "control.request";
    public const string ControlReleaseLease = "control.release";
    public const string ControlGrantTo = "control.grant";
    public const string ControlGetState = "control.state";

    // --- устройства ввода (только сведения: отключать их приложение не умеет) ---
    public const string DeviceEnumerate = "device.enumerate";
    public const string DeviceGetState = "device.state";

    // --- звук ---
    public const string AudioGetDevices = "audio.devices";
    public const string AudioSetOptions = "audio.setOptions";
    public const string AudioGetOptions = "audio.options";

    // --- буфер обмена ---
    public const string ClipboardGetText = "clipboard.getText";
    public const string ClipboardSetText = "clipboard.setText";

    // --- диагностика ---
    public const string StatsGet = "stats.get";
    public const string ServerInfo = "server.info";
}

/// <summary>Имена событий, отправляемых сервером клиенту (MessageType.Event).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class RpcEvents
{
    public const string Notification = "notify";
    public const string DeviceStateChanged = "device.stateChanged";
    public const string ControlLeaseChanged = "control.leaseChanged";
    public const string AudioStateChanged = "audio.stateChanged";
    public const string QualityChanged = "video.qualityChanged";
    public const string SessionEnding = "session.ending";
    public const string ClipboardChanged = "clipboard.changed";
    public const string PeerList = "peers.list";
}

/// <summary>Коды причин отключения.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class DisconnectCodes
{
    public const string Normal = "normal";
    public const string AuthFailed = "auth-failed";
    public const string ProtocolMismatch = "protocol-mismatch";
    public const string Timeout = "timeout";
    public const string ServerShutdown = "server-shutdown";
    public const string Kicked = "kicked";
    public const string ServerError = "server-error";
    public const string NotController = "not-controller";

    // Коды на стороне клиента (в ClientHello/Disconnect от клиента)
    public const string ClientClosed = "client-closed";
    public const string BadKeyFile = "bad-key-file";
}
