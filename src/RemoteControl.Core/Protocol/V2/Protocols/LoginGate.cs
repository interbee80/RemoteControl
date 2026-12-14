using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Правило протокола: пока вход не выполнен, никакие команды, кроме самого входа,
/// не разрешены — ни на отправку, ни на приём.
/// </summary>
/// <remarks>
/// Состояние живёт отдельно от соединения и знает только три вещи: команда входа,
/// ответ на неё и служебное поддержание связи. Список команд здесь не дублируется:
/// до входа пропускаются ровно те типы, которые перечислены в
/// <see cref="IsAllowedBeforeLogin"/>, всё остальное — независимо от того, знает ли
/// эта сборка такую команду.
/// </remarks>
public sealed class LoginGate
{
    private int _state = (int)SessionState.Anonymous;

    /// <summary>Текущее состояние сеанса.</summary>
    public SessionState State => (SessionState)Volatile.Read(ref _state);

    public bool IsAuthenticated => State == SessionState.Authenticated;

    public bool IsClosed => State == SessionState.Closed;

    /// <summary>
    /// Команды, которые разрешены до входа: запрос входа, ответ на него, корректное
    /// завершение и проверка живучести (иначе зависшее до входа соединение не отличить
    /// от живого).
    /// </summary>
    public static bool IsAllowedBeforeLogin(CommandType type)
        => type is CommandType.LoginRequest or CommandType.LoginResult
            or CommandType.Ping or CommandType.Pong or CommandType.Bye;

    /// <summary>Можно ли отправить команду в текущем состоянии.</summary>
    public bool CanSend(CommandType type) => IsAllowed(type);

    /// <summary>Можно ли принять команду в текущем состоянии.</summary>
    public bool CanReceive(CommandType type) => IsAllowed(type);

    private bool IsAllowed(CommandType type) => State switch
    {
        SessionState.Authenticated => true,
        SessionState.Anonymous => IsAllowedBeforeLogin(type),
        _ => false,
    };

    /// <summary>
    /// Учитывает результат входа: успешный открывает сеанс, любой другой оставляет его
    /// без входа — попытку можно повторить. Возвращает <c>true</c>, если сеанс открыт
    /// именно этим вызовом (повторный успешный результат ничего не меняет).
    /// </summary>
    public bool ApplyLoginResult(LoginStatus status)
    {
        if (status != LoginStatus.Ok)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _state, (int)SessionState.Authenticated,
            (int)SessionState.Anonymous) == (int)SessionState.Anonymous;
    }

    /// <summary>Соединение закрыто: не разрешено ничего.</summary>
    public void MarkClosed() => Interlocked.Exchange(ref _state, (int)SessionState.Closed);

    /// <summary>Возврат в исходное состояние (новое соединение тем же объектом).</summary>
    public void Reset() => Volatile.Write(ref _state, (int)SessionState.Anonymous);
}
