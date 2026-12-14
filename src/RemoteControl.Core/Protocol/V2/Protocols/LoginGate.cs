using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Правило протокола: пока соединение не «открыто», посторонние команды не разрешены —
/// ни на отправку, ни на приём. Что открывает соединение, зависит от его роли.
/// </summary>
/// <remarks>
/// На управляющем соединении открывает вход (<c>LoginRequest</c> → <c>LoginResult</c>);
/// на соединении данных — привязка (<c>Bind</c> → <c>BindOk</c>). Так пароль и ключ
/// передаются ровно один раз, на управляющем соединении, и не гуляют по всем потокам.
/// </remarks>
public sealed class LoginGate
{
    private int _state = (int)SessionState.Anonymous;

    /// <param name="role">Роль соединения: управляющее или данных.</param>
    public LoginGate(SessionRole role = SessionRole.Control) => Role = role;

    /// <summary>Роль соединения, для которого действует правило.</summary>
    public SessionRole Role { get; }

    /// <summary>Текущее состояние сеанса.</summary>
    public SessionState State => (SessionState)Volatile.Read(ref _state);

    public bool IsAuthenticated => State == SessionState.Authenticated;

    public bool IsClosed => State == SessionState.Closed;

    /// <summary>
    /// Команды, которые разрешены до открытия соединения: на управляющем — вход и служебные,
    /// на соединении данных — привязка и служебные. Служебные (ping/pong/bye) нужны, чтобы
    /// зависшее соединение отличалось от живого.
    /// </summary>
    public bool IsAllowedBeforeLogin(CommandType type) => Role switch
    {
        SessionRole.Data => type is CommandType.Bind or CommandType.BindOk
            or CommandType.Ping or CommandType.Pong or CommandType.Bye,
        _ => type is CommandType.LoginRequest or CommandType.LoginResult
            or CommandType.Ping or CommandType.Pong or CommandType.Bye,
    };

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

        return Open();
    }

    /// <summary>
    /// Соединение данных привязано к сеансу: дальше на нём разрешены команды потока.
    /// Возвращает <c>true</c>, если соединение открыто именно этим вызовом.
    /// </summary>
    public bool MarkBound() => Open();

    /// <summary>Соединение закрыто: не разрешено ничего.</summary>
    public void MarkClosed() => Interlocked.Exchange(ref _state, (int)SessionState.Closed);

    /// <summary>Возврат в исходное состояние (новое соединение тем же объектом).</summary>
    public void Reset() => Volatile.Write(ref _state, (int)SessionState.Anonymous);

    private bool Open()
        => Interlocked.CompareExchange(ref _state, (int)SessionState.Authenticated,
            (int)SessionState.Anonymous) == (int)SessionState.Anonymous;
}
