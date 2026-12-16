using System.Collections.Concurrent;
using System.Security.Cryptography;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Sessions;

/// <summary>
/// Выданные токены сеансов: выдача при входе, проверка при привязке соединения данных,
/// освобождение при завершении сеанса.
/// </summary>
/// <remarks>
/// Токен — случайные 32 байта из криптографического генератора. Пароль и ключ проверяются
/// один раз на управляющем соединении; соединения данных предъявляют только токен, поэтому
/// по проводу секреты больше не ходят.
/// <para>
/// Хранилище живёт в памяти процесса сервера: токен действителен, пока живёт сеанс. Перезапуск
/// сервера обесценивает все токены — клиент это увидит как <see cref="BindStatus.BadToken"/>
/// и подключится заново.
/// </para>
/// </remarks>
public sealed class SessionTokenRegistry
{
    /// <summary>Размер токена в байтах.</summary>
    public const int TokenBytes = BindCommand.TokenBytes;

    private readonly ConcurrentDictionary<string, SessionTicket> _tickets = new(StringComparer.Ordinal);

    /// <summary>Сколько токенов выдано и ещё не освобождено.</summary>
    public int Count => _tickets.Count;

    /// <summary>Выдаёт новый токен для сеанса.</summary>
    /// <param name="sessionId">Идентификатор сеанса — для журнала и сопоставления.</param>
    public SessionTicket Issue(string sessionId)
    {
        var token = RandomNumberGenerator.GetBytes(TokenBytes);
        var ticket = new SessionTicket(token, sessionId);
        _tickets[Key(token)] = ticket;
        return ticket;
    }

    /// <summary>
    /// Проверяет токен и привязывает поток. Возвращает <c>false</c> с причиной, если токен
    /// неизвестен, поток неизвестен или уже привязан.
    /// </summary>
    public bool TryBind(ReadOnlySpan<byte> token, DataStreamKind kind, out SessionTicket? ticket,
        out BindStatus status)
    {
        ticket = null;

        if (kind == DataStreamKind.Unknown)
        {
            status = BindStatus.UnknownStream;
            return false;
        }

        if (token.Length != TokenBytes || !_tickets.TryGetValue(Key(token), out var found))
        {
            status = BindStatus.BadToken;
            return false;
        }

        if (!found.TryBind(kind))
        {
            ticket = found;
            status = BindStatus.AlreadyBound;
            return false;
        }

        ticket = found;
        status = BindStatus.Ok;
        return true;
    }

    /// <summary>Освобождает токен (сеанс завершён). Возвращает <c>false</c>, если токен неизвестен.</summary>
    public bool Release(ReadOnlySpan<byte> token)
        => token.Length == TokenBytes && _tickets.TryRemove(Key(token), out _);

    /// <summary>Находит сеанс по токену, ничего не привязывая.</summary>
    public bool TryFind(ReadOnlySpan<byte> token, out SessionTicket? ticket)
    {
        ticket = null;
        return token.Length == TokenBytes && _tickets.TryGetValue(Key(token), out ticket);
    }

    /// <summary>Забывает все токены (остановка сервера).</summary>
    public void Clear() => _tickets.Clear();

    private static string Key(ReadOnlySpan<byte> token) => Convert.ToHexString(token);
}
