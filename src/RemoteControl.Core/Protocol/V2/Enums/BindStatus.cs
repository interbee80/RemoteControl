namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Итог привязки соединения данных к сеансу.</summary>
public enum BindStatus : ushort
{
    /// <summary>Соединение привязано, поток можно начинать.</summary>
    Ok = 0,

    /// <summary>Токен неизвестен, просрочен или сеанс уже закрыт.</summary>
    BadToken = 1,

    /// <summary>Вид потока неизвестен или не разрешён этому сеансу.</summary>
    UnknownStream = 2,

    /// <summary>Поток этого вида уже привязан: второй раз одним токеном не открыть.</summary>
    AlreadyBound = 3,

    /// <summary>Привязка запрещена (политика сервера, нет прав).</summary>
    NotAllowed = 4,

    /// <summary>Достигнут предел соединений данных на сеанс.</summary>
    TooManyStreams = 5,
}
