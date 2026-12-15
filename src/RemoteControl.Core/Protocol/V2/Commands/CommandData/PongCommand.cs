using RemoteControl.Core.Protocol.V2.Enums;
using System.Reflection;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>Ответ на пинг.</summary>
public sealed class PongCommand : BaseCommandData
{
    public override CommandType CommandType => CommandType.Pong;

    /// <summary>Полей нет: команда без данных.</summary>
    protected override PropertyInfo?[]? Schema => [];

    public override string ToString() => "Понг";
}
