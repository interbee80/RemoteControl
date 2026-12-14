namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Итог шага обновления сервера.</summary>
public enum UpdateStatus : ushort
{
    /// <summary>Принято: заявка одобрена или пакет принят.</summary>
    Accepted = 0,

    /// <summary>Обновление уже идёт — этот запрос отклонён, повторите позже.</summary>
    Busy = 1,

    /// <summary>Версия пакета не новее установленной.</summary>
    NotNewer = 2,

    /// <summary>Пакет больше допустимого размера.</summary>
    TooLarge = 3,

    /// <summary>Обновление запрещено политикой сервера или не хватает прав.</summary>
    Denied = 4,

    /// <summary>Пакет уже принят, идёт применение: сервер перезапустится.</summary>
    Applying = 5,

    /// <summary>Передача неизвестна (не было заявки или она уже завершена).</summary>
    BadTransfer = 6,

    /// <summary>Куски пришли не по порядку или с разрывом.</summary>
    WrongOffset = 7,

    /// <summary>Контрольная сумма принятого пакета не совпала с заявленной.</summary>
    HashMismatch = 8,

    /// <summary>Передача прервана: клиент отключился, истекло время или ошибка записи.</summary>
    Aborted = 9,

    /// <summary>Ошибка на стороне сервера (не хватило места, не удалось подготовить файлы).</summary>
    Failed = 10,

    /// <summary>Пакет принят и проверен, но ещё не применён.</summary>
    Received = 11,
}
