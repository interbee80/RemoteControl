using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;

namespace RemoteControl.Server.Config;

/// <summary>Настройки сервера (server.json в %ProgramData%\RemoteControl).</summary>
public sealed class ServerConfig
{
    public int Port { get; set; } = 7443;

    /// <summary>IP-адрес прослушивания: 0.0.0.0 — все интерфейсы.</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    public string ServerName { get; set; } = Environment.MachineName;

    /// <summary>Дополнительные имена/IP для сертификата сервера.</summary>
    public List<string> HostNames { get; set; } = [];

    public bool Enabled { get; set; } = true;

    /// <summary>Разрешить захват защищённого рабочего стола (UAC, экран входа).</summary>
    public bool CaptureSecureDesktop { get; set; } = true;

    public bool RequireClientCertificate { get; set; } = true;

    public int MaxSessions { get; set; } = 8;

    /// <summary>Запускать агента от SYSTEM (нужно для защищённого рабочего стола).</summary>
    public bool PreferSystemAgent { get; set; } = true;

    public int AgentRestartDelayMs { get; set; } = 3000;

    /// <summary>Разрешить управление аппаратными устройствами.</summary>
    public bool AllowDeviceControl { get; set; } = true;

    /// <summary>Разрешить перезагрузку/выключение/завершение сеанса.</summary>
    public bool AllowPowerOperations { get; set; } = true;

    /// <summary>Разрешить отправку Ctrl+Alt+Del.</summary>
    public bool AllowSendSas { get; set; } = true;

    /// <summary>Разрешить приём пакетов обновления от клиента (право Update).</summary>
    public bool AllowUpdates { get; set; } = true;

    /// <summary>Значение авто-восстановления устройств по умолчанию, с (0 — при завершении сеанса).</summary>
    public int DeviceAutoRestoreSeconds { get; set; } = 0;

    /// <summary>Обязательное подтверждение риска при отключении устройств.</summary>
    public bool RequireDeviceLockConfirmation { get; set; } = true;

    public bool EnableClipboard { get; set; } = true;

    /// <summary>Отвечать на широковещательные UDP-запросы поиска серверов в локальной сети.</summary>
    public bool DiscoveryEnabled { get; set; } = true;

    /// <summary>Порт UDP-обнаружения (по умолчанию 54320).</summary>
    public int DiscoveryPort { get; set; } = Core.Discovery.DiscoveryProtocol.DefaultPort;

    /// <summary>Адрес прослушивания UDP-обнаружения.</summary>
    public string DiscoveryBindAddress { get; set; } = "0.0.0.0";

    public QualityProfileDto DefaultQuality { get; set; } = QualityProfileDto.FromPreset(QualityPresets.Balanced);

    public AudioOptionsDto DefaultAudio { get; set; } = new();

    public LogLevel LogLevel { get; set; } = LogLevel.Info;

    public int MaxLogMegabytes { get; set; } = 16;

    /// <summary>Версия конфигурации — для будущих миграций.</summary>
    public int ConfigVersion { get; set; } = 1;

    public void Normalize()
    {
        Port = Port is > 0 and < 65536 ? Port : 7443;
        if (string.IsNullOrWhiteSpace(ServerName))
        {
            ServerName = Environment.MachineName;
        }

        MaxSessions = Math.Clamp(MaxSessions, 1, 64);
        AgentRestartDelayMs = Math.Clamp(AgentRestartDelayMs, 500, 60_000);
        DeviceAutoRestoreSeconds = Math.Clamp(DeviceAutoRestoreSeconds, 0, 86_400);
        MaxLogMegabytes = Math.Clamp(MaxLogMegabytes, 1, 256);
        DiscoveryPort = DiscoveryPort is > 0 and < 65536
            ? DiscoveryPort
            : Core.Discovery.DiscoveryProtocol.DefaultPort;
        if (string.IsNullOrWhiteSpace(DiscoveryBindAddress))
        {
            DiscoveryBindAddress = "0.0.0.0";
        }
        DefaultQuality.Normalize();
        DefaultAudio.Normalize();
        HostNames = HostNames.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Serialize(ServerConfig config) => JsonSerializer.Serialize(config, RcJson.Options);

    public static ServerConfig? Deserialize(string json)
        => JsonSerializer.Deserialize<ServerConfig>(json, RcJson.Options);
}
