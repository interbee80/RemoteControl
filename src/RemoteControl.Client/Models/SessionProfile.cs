using System.Text.Json.Serialization;

namespace RemoteControl.Client.Models;

/// <summary>Сохранённый сеанс (профиль подключения).</summary>
public sealed class SessionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "Новый сеанс";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7443;

    /// <summary>"server-password", "keyfile" или "windows".</summary>
    public string AuthMode { get; set; } = "server-password";

    /// <summary>Путь к файлу-ключу (режим «файл-ключ»); содержимое читается при подключении.</summary>
    public string? KeyFilePath { get; set; }

    /// <summary>Логин учётной записи Windows на сервере (режим «учётная запись»).</summary>
    public string? UserName { get; set; }

    /// <summary>Пароль (сервера или учётной записи), зашифрованный DPAPI. Пусто — спрашивать каждый раз.</summary>
    public string? ProtectedPassword { get; set; }

    public string? Group { get; set; }
    public string? Notes { get; set; }

    public string QualityPreset { get; set; } = "balanced";
    public int MaxFps { get; set; } = 20;
    public int JpegQuality { get; set; } = 70;
    public double Scale { get; set; } = 1.0;
    public bool UseCustomQuality { get; set; }

    public bool EnableSystemAudio { get; set; }
    public bool EnableMicrophoneToServer { get; set; }
    public int PlaybackVolume { get; set; } = 80;

    public bool AutoReconnect { get; set; } = true;
    public bool DrawCursor { get; set; } = true;

    /// <summary>
    /// Разрешить подключение к серверу, работающему на этом же компьютере.
    /// По умолчанию запрещено: управление машиной через неё же даёт эхо ввода и картинки.
    /// Флаг предназначен для отладки и автотестов.
    /// </summary>
    public bool AllowSelfConnection { get; set; }

    public int ConnectCount { get; set; }
    public string? LastConnectedUtc { get; set; }
    public string? LastError { get; set; }

    [JsonIgnore]
    public string Address => $"{Host}:{Port}";

    [JsonIgnore]
    public string DisplayDetail
    {
        get
        {
            var last = DateTime.TryParse(LastConnectedUtc, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                ? when.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
                : "не подключались";
            var auth = AuthMode switch
            {
                "keyfile" => "файл-ключ",
                "windows" => "учётная запись ПК",
                _ => "пароль сервера",
            };
            return $"{Address} · {auth} · {last}";
        }
    }

    public SessionProfile Clone() => (SessionProfile)MemberwiseClone();
}

/// <summary>Корневой документ файла sessions.json.</summary>
public sealed class ClientSettings
{
    public int Version { get; set; } = 1;
    public List<SessionProfile> Profiles { get; set; } = [];
    public string? LastProfileId { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    /// <summary>
    /// Перехватывать системные комбинации (Win, Alt+Tab, Ctrl+Esc) и отправлять их на сервер.
    /// По умолчанию выключено: включённый перехват забирает клавиатуру у системы, и делать
    /// это без явного желания оператора нельзя.
    /// </summary>
    public bool CaptureSystemKeys { get; set; }

    /// <summary>Порт UDP-поиска серверов в локальной сети (по умолчанию 54320).</summary>
    public int DiscoveryPort { get; set; } = Core.Discovery.DiscoveryProtocol.DefaultPort;

    /// <summary>Сколько секунд ждать ответы серверов при поиске.</summary>
    public double DiscoveryTimeoutSeconds { get; set; } = 2.5;

    /// <summary>Подключаться автоматически, если при поиске найден ровно один сервер.</summary>
    public bool DiscoveryConnectSingle { get; set; }
}
