using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Interfaces;

namespace RemoteControl.Core.Protocol.V2.Extensions;

/// <summary>
/// Отправка команд, которые сами сообщают свой тип и сами собирают данные.
/// </summary>
/// <remarks>
/// Отдельный слой нужен, чтобы вызывающему коду не приходилось писать
/// <c>Send(command.CommandType, command.GenerateData())</c> и чтобы правила сеанса
/// по-прежнему проверялось в одном месте — внутри реализации
/// <see cref="IProtocol"/>.
/// </remarks>
public static class ProtocolCommandExtensions
{
    /// <summary>Отправляет команду: тип и данные берутся у неё самой.</summary>
    public static Task Send(this IProtocol protocol, BaseCommandData command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(command);
        return protocol.Send(command.CommandType, command.GenerateData(), cancellationToken);
    }
}
