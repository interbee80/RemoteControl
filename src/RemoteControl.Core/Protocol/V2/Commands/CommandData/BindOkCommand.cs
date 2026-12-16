using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Итог привязки (<see cref="Enums.CommandType.BindOk"/>, сервер → клиент).
/// Данные: <c>[u16 статус][u32 длина текста][UTF-8]</c>.
/// </summary>
/// <remarks>
/// Клиент ждёт этот ответ прежде, чем начинать поток: при отказе соединение закрывается, и
/// клиент знает причину — токен протух, поток уже открыт, прав нет. Параметры самого потока
/// (для видео — геометрия экрана) приходят отдельной командой по этому же соединению.
/// </remarks>
public sealed class BindOkCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(BindOkCommand).GetProperty(nameof(Status)),
        typeof(BindOkCommand).GetProperty(nameof(Reason)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private BindOkCommand()
    {
    }

    /// <param name="status">Итог привязки.</param>
    /// <param name="reason">Пояснение для человека; пусто — пояснения нет.</param>
    public BindOkCommand(BindStatus status, string? reason = null)
    {
        Status = status;
        Reason = reason ?? string.Empty;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.BindOk;

    /// <summary>Итог привязки.</summary>
    public BindStatus Status { get; private set; }

    /// <summary>Пояснение для человека.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Соединение привязано, поток можно начинать.</summary>
    public bool IsSuccess => Status == BindStatus.Ok;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString()
        => Reason.Length == 0 ? $"привязка: {Status}" : $"привязка: {Status} («{Reason}»)";
}
