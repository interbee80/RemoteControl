namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Состояние сеанса обмена.</summary>
public enum SessionState : byte
{
    /// <summary>Соединение установлено, вход не выполнен: разрешены только команды входа.</summary>
    Anonymous = 0,

    /// <summary>Вход выполнен: разрешены все команды.</summary>
    Authenticated = 1,

    /// <summary>Соединение закрыто: не разрешено ничего.</summary>
    Closed = 2,
}
