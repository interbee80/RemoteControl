using RemoteControl.Core.Protocol.V2.Enums;
using System.Reflection;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>Проверка живости соединения: клиент спрашивает, сервер отвечает Pong.</summary>
/// <remarks>
/// Нужна не только для «жив ли»: сервер закрывает сеанс, если команды не приходят дольше
/// заданного времени, и без пинга простаивающий, но живой сеанс был бы разорван.
/// </remarks>
public sealed class PingCommand : BaseCommandData
{
    public override CommandType CommandType => CommandType.Ping;

    /// <summary>Полей нет: команда без данных.</summary>
    protected override PropertyInfo?[]? Schema => [];

    public override string ToString() => "Пинг";
}
