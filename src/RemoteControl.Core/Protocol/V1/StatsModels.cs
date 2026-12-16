#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Статистика одного подключённого сеанса (для панели диагностики клиента).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class SessionStatisticsDto
{
    public string SessionId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string RemoteAddress { get; set; } = string.Empty;
    public bool IsController { get; set; }
    public bool ViaCertificate { get; set; }
    public string Quality { get; set; } = string.Empty;
    public string ConnectedUtc { get; set; } = string.Empty;
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public long VideoFramesSent { get; set; }
    public long VideoFramesDropped { get; set; }
    public double Fps { get; set; }
}

/// <summary>Сводная статистика сервера (RPC stats.get).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class ServerStatsDto
{
    public List<SessionStatisticsDto> Sessions { get; set; } = [];
    public string? AgentState { get; set; }
    public int AgentSessionId { get; set; } = -1;
    public bool AgentConnected { get; set; }
    public double ServerFps { get; set; }
    public string? Screen { get; set; }
    public long UptimeSeconds { get; set; }
    public string? ControllerSessionId { get; set; }

    /// <summary>Порт UDP-обнаружения (0 — обнаружение отключено).</summary>
    public int DiscoveryPort { get; set; }

    public long DiscoveryRequests { get; set; }
    public long DiscoveryResponses { get; set; }
    public long DiscoveryRejected { get; set; }
}
