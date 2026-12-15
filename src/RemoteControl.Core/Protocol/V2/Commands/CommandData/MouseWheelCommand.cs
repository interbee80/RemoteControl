using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Прокрутка колеса мыши в точке экрана. Отдельная команда от нажатий кнопок: у колеса своя
/// величина и своё поведение (одно событие — один щелчок, без пары Up/Down).
/// </summary>
/// <remarks>
/// Координаты — 0..65535 по области виртуального стола, как у нажатий.
/// <c>Delta</c> положительная — прокрутка от себя (вверх), отрицательная — на себя; величина
/// кратна WHEEL_DELTA (120), как в Win32.
/// </remarks>
public sealed class MouseWheelCommand : BaseCommandData
{
    public MouseWheelCommand()
    {
    }

    public MouseWheelCommand(ushort x, ushort y, int delta)
    {
        X = x;
        Y = y;
        Delta = delta;
    }

    /// <summary>Горизонтальная доля области стола, 0..65535.</summary>
    public ushort X { get; set; }

    /// <summary>Вертикальная доля области стола, 0..65535.</summary>
    public ushort Y { get; set; }

    /// <summary>Величина прокрутки, кратная 120.</summary>
    public int Delta { get; set; }

    public override CommandType CommandType => CommandType.MouseWheel;

    /// <summary>Поля в порядке записи: координаты и величина прокрутки.</summary>
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(MouseWheelCommand).GetProperty(nameof(X)),
        typeof(MouseWheelCommand).GetProperty(nameof(Y)),
        typeof(MouseWheelCommand).GetProperty(nameof(Delta)),
    ];

    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => $"Колесо {Delta} в ({X},{Y})";
}
