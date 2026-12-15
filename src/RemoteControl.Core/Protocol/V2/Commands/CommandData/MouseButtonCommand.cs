using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Нажатие или отпускание кнопки мыши в точке экрана.
/// </summary>
/// <remarks>
/// Координаты те же, что у курсора: <c>X</c> и <c>Y</c> — 0..65535 по области виртуального
/// стола. Клиент не знает, где на сервере стоит экран, а сервер сам переводит долю в точку
/// (в том числе для мониторов с отрицательными координатами). Колесо передаётся отдельной
/// командой <see cref="MouseWheelCommand"/>: это не кнопка, у него своя величина прокрутки.
/// </remarks>
public sealed class MouseButtonCommand : BaseCommandData
{
    public MouseButtonCommand()
    {
    }

    public MouseButtonCommand(ushort x, ushort y, MouseButtonKind button, MouseButtonAction action)
    {
        X = x;
        Y = y;
        Button = button;
        Action = action;
    }

    /// <summary>Горизонтальная доля области стола, 0..65535.</summary>
    public ushort X { get; set; }

    /// <summary>Вертикальная доля области стола, 0..65535.</summary>
    public ushort Y { get; set; }

    /// <summary>Какая кнопка.</summary>
    public MouseButtonKind Button { get; set; }

    /// <summary>Нажата или отпущена.</summary>
    public MouseButtonAction Action { get; set; }

    public override CommandType CommandType => CommandType.MouseButton;

    /// <summary>Поля в порядке записи: координаты, кнопка, действие.</summary>
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(MouseButtonCommand).GetProperty(nameof(X)),
        typeof(MouseButtonCommand).GetProperty(nameof(Y)),
        typeof(MouseButtonCommand).GetProperty(nameof(Button)),
        typeof(MouseButtonCommand).GetProperty(nameof(Action)),
    ];

    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => $"{Button} {Action} в ({X},{Y})";
}
