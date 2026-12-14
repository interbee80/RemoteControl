namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>
/// Способ входа. Три варианта, ни один не требует сертификатов и выдачи чего-либо
/// через УЦ — как и в v1, меняется только транспорт, а не политика.
/// </summary>
public enum LoginType : ushort
{
    Unknown = 0,

    /// <summary>Статический пароль сервера, заданный при установке.</summary>
    ServerPassword = 1,

    /// <summary>Учётная запись Windows сервера из группы «Администраторы».</summary>
    WindowsAccount = 2,

    /// <summary>Файл-ключ: произвольные байты 32…256, копия лежит в каталоге keys сервера.</summary>
    KeyFile = 3,
}
