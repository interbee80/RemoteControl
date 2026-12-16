using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Client.Models;

/// <summary>Способ входа, доступный в интерфейсе клиента.</summary>
/// <remarks>
/// Отдельно от протокольного <see cref="LoginType"/>: в интерфейсе нужны ещё и подписи, а
/// значение <c>Unknown</c> пользователю показывать нечего. Значения совпадают с протоколом,
/// поэтому перевод — приведение типа.
/// </remarks>
public enum ClientLoginType
{
    /// <summary>Статический пароль сервера, заданный при установке.</summary>
    ServerPassword = LoginType.ServerPassword,

    /// <summary>Учётная запись Windows с правами администратора на сервере.</summary>
    WindowsAccount = LoginType.WindowsAccount,

    /// <summary>Ключ: произвольные байты, копия которых лежит на сервере.</summary>
    Key = LoginType.KeyFile,
}
