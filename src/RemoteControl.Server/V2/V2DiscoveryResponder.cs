using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Discovery.V2;
using RemoteControl.Core.Util;

namespace RemoteControl.Server.V2;

/// <summary>
/// Отвечает на UDP-запросы обнаружения от имени сервера экрана: имя, адрес, порт и версия.
/// </summary>
/// <remarks>
/// Работает рядом с самим сервером и живёт столько же: если пользователь не вошёл и порт не
/// слушается, отвечать «я тут сервер» тоже нечестно. Версия в ответе — та же, что в сборке:
/// по ней клиент в списке подключений видит, требует ли сервер обновления, ещё до входа.
/// </remarks>
public sealed class V2DiscoveryResponder : IDisposable
{
    /// <summary>Способы входа, которые умеет сервер v2: все три, как и в старом протоколе.</summary>
    private static readonly string[] AuthModes = ["server-password", "keyfile", "windows"];

    private readonly DiscoveryListener _listener;
    private readonly string _serverName;
    private readonly int _serverPort;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    /// <param name="serverPort">TCP-порт сервера — его называем в ответе.</param>
    /// <param name="discoveryPort">UDP-порт обнаружения.</param>
    /// <param name="serverName">Имя сервера для ответа; по умолчанию — имя машины.</param>
    public V2DiscoveryResponder(int serverPort, int discoveryPort = DiscoveryWire.DefaultPort,
        string? serverName = null)
    {
        _serverPort = serverPort;
        _serverName = string.IsNullOrWhiteSpace(serverName) ? Environment.MachineName : serverName.Trim();
        _listener = new DiscoveryListener(BuildResponse, discoveryPort);
    }

    /// <summary>Порт обнаружения.</summary>
    public int Port => _listener.Port;

    /// <summary>Сколько запросов обслужено.</summary>
    public long RequestsHandled => _listener.RequestsHandled;

    /// <summary>Сколько ответов отправлено.</summary>
    public long ResponsesSent => _listener.ResponsesSent;

    /// <summary>Запускает ответчик. Возвращает <c>false</c>, если порт занять не удалось.</summary>
    public bool Start()
    {
        var started = _listener.Start();
        if (started)
        {
            Log.Info($"Обнаружение: отвечаю на UDP {_listener.Port}, версия {BuildVersion.Current}",
                nameof(V2DiscoveryResponder));
        }

        return started;
    }

    /// <summary>Собирает ответ: вызывается на каждый запрос, чтобы версия и время были свежими.</summary>
    private DiscoveryResponse BuildResponse() => new()
    {
        ServerName = _serverName,
        Machine = Environment.MachineName,
        Port = _serverPort,
        ServerVersion = BuildVersion.Current,
        ProtocolVersion = DiscoveryWire.Version,
        OsVersion = Environment.OSVersion.VersionString,
        AllowedAuthModes = [.. AuthModes],
        UptimeSeconds = (int)Math.Max(0, (DateTime.UtcNow - _startedUtc).TotalSeconds),
    };

    public void Dispose() => _listener.Dispose();
}
