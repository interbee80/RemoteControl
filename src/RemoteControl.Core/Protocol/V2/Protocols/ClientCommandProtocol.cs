using System.Net.Sockets;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Протокол клиента: команды не ограничивает ни в одну сторону.
/// </summary>
/// <remarks>
/// Клиент уже выбрал сервер по адресу, проверил TLS и выполнил вход — дальше ограничивать
/// себя ему нечем и незачем: он обязан принимать всё, что сервер решит прислать (ответы
/// входа, кадры, настройки, итоги обновления), и отправлять всё, что решил сам.
/// <para>
/// Ограничения — забота сервера: именно он решает, что разрешено до входа и что после
/// (см. <see cref="ServerCommandProtocol"/>). Держать ту же таблицу на клиенте значило бы
/// иметь два описания одного правила, которые разойдутся.
/// </para>
/// </remarks>
public sealed class ClientCommandProtocol : CommandProtocol
{
    /// <summary>Подключается к серверу по TCP и запускает обмен (сторона клиента).</summary>
    public static Task<ClientCommandProtocol> ConnectAsync(string host, int port,
        CancellationToken cancellationToken = default)
        => ConnectCoreAsync<ClientCommandProtocol>(host, port, cancellationToken);

    /// <summary>Принимает соединение: нужно самотесту, где клиентская сторона слушает.</summary>
    public static Task<ClientCommandProtocol> AcceptAsync(TcpListener listener,
        CancellationToken cancellationToken = default)
        => AcceptCoreAsync<ClientCommandProtocol>(listener, cancellationToken);

    /// <inheritdoc />
    protected override string PolicyState => "клиент команды не ограничивает";

    /// <inheritdoc />
    protected override bool IsAllowed(CommandType type, CommandFlow flow)
    {
        _ = type;
        _ = flow;
        return true;
    }
}
