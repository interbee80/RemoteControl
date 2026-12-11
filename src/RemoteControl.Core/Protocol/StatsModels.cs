namespace RemoteControl.Core.Protocol;

/// <summary>Статистика одного подключённого сеанса (для панели диагностики клиента).</summary>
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
public sealed class ServerStatsDto
{
    public List<SessionStatisticsDto> Sessions { get; set; } = [];
    public string? AgentState { get; set; }
    public int AgentSessionId { get; set; } = -1;
    public bool AgentConnected { get; set; }
    public bool DevicesLocked { get; set; }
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
