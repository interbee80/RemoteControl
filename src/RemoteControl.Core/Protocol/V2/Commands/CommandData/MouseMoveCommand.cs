using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Перемещение указателя в точку экрана без нажатия кнопок.
/// </summary>
/// <remarks>
/// Координаты — те же доли 0..65535 по области виртуального стола, что у нажатий и колеса.
/// Отдельная команда, потому что перемещений в разы больше, чем кликов: у неё нет ни кнопки,
/// ни состояния, а на сервере она превращается в одну запись <c>MouseMove</c>.
/// </remarks>
public sealed class MouseMoveCommand : BaseCommandData
{
    public MouseMoveCommand()
    {
    }

    public MouseMoveCommand(ushort x, ushort y)
    {
        X = x;
        Y = y;
    }

    /// <summary>Горизонтальная доля области стола, 0..65535.</summary>
    public ushort X { get; set; }

    /// <summary>Вертикальная доля области стола, 0..65535.</summary>
    public ushort Y { get; set; }

    public override CommandType CommandType => CommandType.MouseMove;

    /// <summary>Поля в порядке записи: координаты.</summary>
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(MouseMoveCommand).GetProperty(nameof(X)),
        typeof(MouseMoveCommand).GetProperty(nameof(Y)),
    ];

    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => $"Курсор в ({X},{Y})";
}
