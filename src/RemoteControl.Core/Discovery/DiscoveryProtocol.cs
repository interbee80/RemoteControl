using System.Net;
using System.Text.Json.Serialization;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Discovery;

/// <summary>
/// Протокол обнаружения серверов в локальной сети (UDP, широковещательная рассылка).
///
/// Обмен предельно простой и не требует аутентификации:
///   клиент → широковещательный запрос  (DiscoveryRequestDto)
///   сервер → ответ unicast отправителю (DiscoveryResponseDto)
///
/// В ответе нет ничего секретного: только имя сервера, адрес подключения, версия и
/// признаки доступных способов входа. Сам сеанс всегда устанавливается по TLS с
/// проверкой сертификата, поэтому подделка ответа не даёт доступа к узлу.
/// </summary>
public static class DiscoveryProtocol
{
    /// <summary>Порт обнаружения по умолчанию. Настраивается в конфигурации сервера и клиента.</summary>
    public const int DefaultPort = 54320;

    /// <summary>Метка протокола: защищает от обработки чужого трафика.</summary>
    public const string Magic = "REMOTECONTROL-DISCOVERY";

    /// <summary>Версия формата пакетов обнаружения.</summary>
    public const int Version = 1;

    /// <summary>Максимальный размер принимаемого датаграмма — защита от мусора и усиления.</summary>
    public const int MaxDatagramBytes = 1024;

    /// <summary>Сколько запросов от одного адреса обрабатывается в секунду.</summary>
    public const int RequestsPerSecondPerAddress = 5;
}

/// <summary>Запрос на поиск серверов (отправляется широковещательно).</summary>
public sealed class DiscoveryRequestDto
{
    public string Magic { get; set; } = DiscoveryProtocol.Magic;
    public int Version { get; set; } = DiscoveryProtocol.Version;

    /// <summary>Случайное значение: сервер обязан вернуть его в ответе, чтобы клиент отбросил чужие пакеты.</summary>
    public string Nonce { get; set; } = string.Empty;

    public string? ClientName { get; set; }
    public string? ClientVersion { get; set; }
}

/// <summary>Ответ сервера на запрос обнаружения.</summary>
public sealed class DiscoveryResponseDto
{
    public string Magic { get; set; } = DiscoveryProtocol.Magic;
    public int Version { get; set; } = DiscoveryProtocol.Version;

    /// <summary>Возвращается из запроса без изменений.</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Отображаемое имя сервера (как в настройках).</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Имя компьютера.</summary>
    public string Machine { get; set; } = string.Empty;

    /// <summary>TCP-порт для подключения (TLS).</summary>
    public int Port { get; set; } = Util.RcPaths.DefaultPort;

    public string ServerVersion { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; } = Protocol.V1.RcJson.ProtocolVersion;
    public string OsVersion { get; set; } = string.Empty;

    /// <summary>Способы входа, разрешённые сервером (пароль / файл-ключ / учётная запись ПК).</summary>
    public List<string> AllowedAuthModes { get; set; } = [];

    /// <summary>Агент запущен и картинка доступна.</summary>
    public bool AgentConnected { get; set; }

    /// <summary>Агент работает от имени SYSTEM (доступны UAC и экран входа).</summary>
    public bool SecureDesktopAvailable { get; set; }

    /// <summary>Сеанс Windows, к которому подключён агент (-1, если неизвестно).</summary>
    public int RemoteSessionId { get; set; } = -1;

    public string? ConsoleUser { get; set; }

    public int UptimeSeconds { get; set; }
    public string TimeUtc { get; set; } = DateTime.UtcNow.ToString("O");

    [JsonIgnore]
    public string Address => $"{Machine}:{Port}";
}

/// <summary>Результат поиска на стороне клиента: ответ сервера плюс сетевые сведения.</summary>
public sealed class DiscoveryResult
{
    public required IPAddress Address { get; init; }
    public required DiscoveryResponseDto Response { get; init; }

    /// <summary>Время от отправки запроса до получения ответа, мс.</summary>
    public double RoundtripMs { get; init; }

    public DateTime ReceivedUtc { get; init; } = DateTime.UtcNow;

    public string DisplayName => string.IsNullOrWhiteSpace(Response.ServerName)
        ? Response.Machine
        : Response.ServerName;

    public string AddressText => $"{Address}:{Response.Port}";

    public string Capabilities
    {
        get
        {
            var parts = new List<string>();
            foreach (var mode in Response.AllowedAuthModes)
            {
                parts.Add(mode switch
                {
                    Protocol.V1.AuthModes.ServerPassword => "пароль сервера",
                    Protocol.V1.AuthModes.KeyFile => "файл-ключ",
                    Protocol.V1.AuthModes.WindowsAccount => "учётная запись ПК",
                    _ => mode,
                });
            }

            if (parts.Count == 0)
            {
                parts.Add("вход запрещён");
            }

            if (Response.AgentConnected)
            {
                parts.Add(Response.SecureDesktopAvailable ? "агент SYSTEM" : "агент");
            }
            else
            {
                parts.Add("агент не запущен");
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>Параметры поиска серверов на клиенте.</summary>
public sealed class DiscoveryScanOptions
{
    public int Port { get; set; } = DiscoveryProtocol.DefaultPort;

    /// <summary>Сколько ждать ответы после последней рассылки.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(2500);

    /// <summary>Сколько раз повторить широковещательный запрос (UDP может теряться).</summary>
    public int Attempts { get; set; } = 2;

    public string ClientName { get; set; } = Environment.MachineName;

    public string? ClientVersion { get; set; }

    /// <summary>Дополнительно опросить 127.0.0.1 (сервер на этом же компьютере).</summary>
    public bool IncludeLoopback { get; set; } = true;
}
