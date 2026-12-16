namespace RemoteControl.Client.Models;

/// <summary>
/// Состояние ПК из списка подключений: отвечает ли он на запрос обнаружения.
/// </summary>
public enum ServerPresence
{
    /// <summary>Ещё не проверяли.</summary>
    Unknown = 0,

    /// <summary>Запрос отправлен, ответа пока нет.</summary>
    Ping = 1,

    /// <summary>Ответил: ПК в сети, сервер запущен.</summary>
    Online = 2,

    /// <summary>Не ответил за отведённое время: ПК выключен, сервер не запущен или порт закрыт.</summary>
    Offline = 3,
}
