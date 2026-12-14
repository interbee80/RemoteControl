using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Запрос опорного кадра (<see cref="Enums.CommandType.VideoKeyframeRequest"/>,
/// клиент → сервер). Данных нет.
/// </summary>
/// <remarks>
/// Нужен, когда картинка на клиенте разошлась с сервером: пропущенные тайлы, ошибки
/// декодирования, переподключение видео-соединения. Обычно опорный кадр сервер шлёт сам —
/// при смене геометрии и по своему таймеру.
/// </remarks>
public sealed class VideoKeyframeRequestCommand : BaseCommandData
{
    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoKeyframeRequest;

    /// <inheritdoc />
    public override byte[] GenerateData() => [];

    /// <summary>Разбирает запрос: данные должны быть пустыми, хвост игнорируется.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoKeyframeRequestCommand? command,
        out string? error)
    {
        // Данных у запроса нет: если что-то пришло, это расширение новой версией — не ошибка.
        _ = data;
        command = new VideoKeyframeRequestCommand();
        error = null;
        return true;
    }

    public override string ToString() => "запрос опорного кадра";
}
