namespace RemoteControl.Core.Update.V2;

/// <summary>Состояние обновления сервера: обновление сервера — одно на всех.</summary>
public enum UpdateState
{
    /// <summary>Никто не обновляет: заявку может подать любой сеанс с правом обновления.</summary>
    Idle = 0,

    /// <summary>Один сеанс передаёт пакет; остальным отказ <c>Busy</c>.</summary>
    Uploading = 1,

    /// <summary>Пакет принят и применяется: сервер скоро перезапустится.</summary>
    Applying = 2,
}
