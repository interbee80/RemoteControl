using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Координаты курсора (<see cref="Enums.CommandType.VideoCursorUpdate"/>, сервер → клиент).
/// Данные: <c>[u16 x][u16 y][u8 видим]</c> — 5 байт.
/// </summary>
/// <remarks>
/// Координаты нормализованы к **области захвата** из <see cref="VideoScreenInfoCommand"/>:
/// 0 — левый/верхний край области, 65535 — правый/нижний. Поэтому отрицательных значений в
/// этой команде не бывает даже при нескольких мониторах: область виртуального стола может
/// начинаться с отрицательной координаты (монитор слева или выше основного), но внутри неё
/// положение всегда приводится к 0…65535.
/// <para>
/// Если курсор вышел за пределы захваченной области (например, захвачен один монитор, а
/// указатель ушёл на другой), сервер выставляет <c>visible = false</c>, а не шлёт координаты
/// вне диапазона.
/// </para>
/// Координаты и вид курсора — разные команды: вид меняется редко, координаты — часто
/// (по умолчанию 10 раз в секунду, настраивается полем <c>CursorRate</c>).
/// Пока от сервера не пришло ни одной такой команды, курсор считается в точке (0,0).
/// </remarks>
public sealed class VideoCursorUpdateCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(VideoCursorUpdateCommand).GetProperty(nameof(X)),
        typeof(VideoCursorUpdateCommand).GetProperty(nameof(Y)),
        typeof(VideoCursorUpdateCommand).GetProperty(nameof(Visible)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private VideoCursorUpdateCommand()
    {
    }

    /// <param name="x">Горизонталь, нормализовано 0…65535 относительно области кадра.</param>
    /// <param name="y">Вертикаль, нормализовано 0…65535 относительно области кадра.</param>
    /// <param name="visible">Показывать ли курсор вообще.</param>
    public VideoCursorUpdateCommand(ushort x, ushort y, bool visible = true)
    {
        X = x;
        Y = y;
        Visible = visible;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoCursorUpdate;

    /// <summary>Горизонталь, нормализовано.</summary>
    public ushort X { get; private set; }

    /// <summary>Вертикаль, нормализовано.</summary>
    public ushort Y { get; private set; }

    /// <summary>Курсор виден.</summary>
    public bool Visible { get; private set; }

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => Visible ? $"курсор {X},{Y}" : $"курсор скрыт ({X},{Y})";
}
