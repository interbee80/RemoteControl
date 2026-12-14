using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Запрос опорного кадра (<see cref="Enums.CommandType.VideoKeyframeRequest"/>,
/// клиент → сервер). Полей нет.
/// </summary>
/// <remarks>
/// Нужен, когда картинка на клиенте разошлась с сервером: пропущенные тайлы, ошибки
/// декодирования, переподключение видео-соединения. Обычно опорный кадр сервер шлёт сам —
/// при смене геометрии и по своему таймеру.
/// </remarks>
public sealed class VideoKeyframeRequestCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields = [];

    /// <summary>Создаёт запрос. Полей нет, поэтому конструктор и открыт: разбор создаёт его же.</summary>
    public VideoKeyframeRequestCommand()
    {
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoKeyframeRequest;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => "запрос опорного кадра";
}
