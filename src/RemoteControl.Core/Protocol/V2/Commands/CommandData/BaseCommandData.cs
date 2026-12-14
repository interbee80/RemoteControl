using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Базовые данные команды обмена: команда сама знает свой тип и сама собирает данные
/// для отправки.
/// </summary>
/// <remarks>
/// Смысл такой модели: раскладка данных живёт рядом с командой, которой она принадлежит.
/// Транспорт получает готовый <c>byte[]</c> и тип — и не знает, что внутри; уровень выше
/// работает с командами как с объектами и не разбирает байты руками.
/// </remarks>
public abstract class BaseCommandData
{
    /// <summary>Тип команды, которой принадлежат эти данные — он же пойдёт в заголовок.</summary>
    public abstract CommandType CommandType { get; }

    /// <summary>Собирает данные команды для отправки.</summary>
    public abstract byte[] GenerateData();
}
