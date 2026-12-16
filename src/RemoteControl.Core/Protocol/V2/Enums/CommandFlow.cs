namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>
/// Судьба команды — по ней раскладываются счётчики метрик.
/// </summary>
public enum CommandFlow : byte
{
    /// <summary>Отправлена этой стороной.</summary>
    Sent = 0,

    /// <summary>Принята этой стороной.</summary>
    Received = 1,

    /// <summary>Отброшена правилом сеанса: команда пришла или отправляется, когда её нельзя.</summary>
    Dropped = 2,

    /// <summary>Не разобрана: битый заголовок, обрыв посреди команды, ошибка формата данных.</summary>
    Failed = 3,
}
