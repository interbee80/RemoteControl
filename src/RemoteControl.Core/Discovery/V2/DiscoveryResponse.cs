namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Ответ сервера на запрос обнаружения: кто он, на каком порту слушает и какой версии.
/// </summary>
/// <remarks>
/// Секретов здесь нет: ни пароля, ни ключа, ни хешей. Всё это проверяется при подключении,
/// а сам обмен нужен только чтобы понять «этот адрес вообще отвечает и что там за сервер».
/// </remarks>
public sealed class DiscoveryResponse
{
    /// <summary>Метка протокола.</summary>
    public string Magic { get; set; } = DiscoveryWire.Magic;

    /// <summary>Версия формата.</summary>
    public int Version { get; set; } = DiscoveryWire.Version;

    /// <summary>Возвращается из запроса без изменений.</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Имя сервера, как в настройках.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Имя компьютера.</summary>
    public string Machine { get; set; } = string.Empty;

    /// <summary>TCP-порт, на котором сервер принимает подключения.</summary>
    public int Port { get; set; }

    /// <summary>
    /// Версия сервера. Ради неё и затевался новый формат: клиент показывает версию в списке
    /// подключений и понимает, нужно ли обновление, ещё до входа.
    /// </summary>
    public string ServerVersion { get; set; } = string.Empty;

    /// <summary>Версия протокола обмена: у v2-сервера — 2.</summary>
    public int ProtocolVersion { get; set; } = 2;

    /// <summary>Версия операционной системы сервера.</summary>
    public string OsVersion { get; set; } = string.Empty;

    /// <summary>Способы входа, разрешённые сервером: пароль, файл-ключ, учётная запись ПК.</summary>
    public List<string> AllowedAuthModes { get; set; } = [];

    /// <summary>Сколько сервер работает, секунд.</summary>
    public int UptimeSeconds { get; set; }

    /// <summary>Отображаемое имя: имя сервера, а если пусто — имя машины.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(ServerName) ? Machine : ServerName;
}
