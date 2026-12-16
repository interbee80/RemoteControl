namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Причина, по которой сервер не принял или изменил присланную настройку.</summary>
public enum ConfigRejectReason : ushort
{
    /// <summary>Поле неизвестно этой версии сервера (новая настройка от более свежего клиента).</summary>
    UnknownField = 0,

    /// <summary>Значение вне допустимых пределов — применено ближайшее допустимое.</summary>
    OutOfRange = 1,

    /// <summary>Настройка недоступна этому сеансу (например, ограничена политикой сервера).</summary>
    NotAllowed = 2,

    /// <summary>Значение не разобрано: длина или тип не соответствуют полю.</summary>
    BadValue = 3,
}