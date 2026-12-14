using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Sessions;

/// <summary>
/// Сеанс, выданный при входе: токен, которым открываются соединения данных, и сведения о том,
/// какие потоки уже привязаны.
/// </summary>
/// <remarks>
/// Поток одного вида открывается один раз. Это не формальность: если по одному токену можно
/// было бы открыть второй видеопоток, украденный токен позволял бы подменить работающий
/// поток своим — клиент видел бы чужую картинку, не понимая, что что-то не так.
/// </remarks>
public sealed class SessionTicket
{
    private readonly HashSet<DataStreamKind> _boundStreams = [];

    /// <param name="token">Токен сеанса.</param>
    /// <param name="sessionId">Идентификатор сеанса — для журнала и сопоставления.</param>
    public SessionTicket(byte[] token, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(token);
        Token = token;
        SessionId = sessionId ?? string.Empty;
        IssuedUtc = DateTime.UtcNow;
    }

    /// <summary>Токен сеанса.</summary>
    public byte[] Token { get; }

    /// <summary>Идентификатор сеанса.</summary>
    public string SessionId { get; }

    /// <summary>Когда выдан токен.</summary>
    public DateTime IssuedUtc { get; }

    /// <summary>Привязанные потоки.</summary>
    public IReadOnlyCollection<DataStreamKind> BoundStreams
    {
        get
        {
            lock (_boundStreams)
            {
                return _boundStreams.ToArray();
            }
        }
    }

    /// <summary>
    /// Отмечает поток как привязанный. Возвращает <c>false</c>, если поток этого вида уже
    /// привязан — второй раз одним токеном его не открыть.
    /// </summary>
    public bool TryBind(DataStreamKind kind)
    {
        lock (_boundStreams)
        {
            return _boundStreams.Add(kind);
        }
    }

    /// <summary>Привязан ли поток этого вида.</summary>
    public bool IsBound(DataStreamKind kind)
    {
        lock (_boundStreams)
        {
            return _boundStreams.Contains(kind);
        }
    }

    public override string ToString()
        => $"сеанс {SessionId}: привязано {BoundStreams.Count} потоков";
}
