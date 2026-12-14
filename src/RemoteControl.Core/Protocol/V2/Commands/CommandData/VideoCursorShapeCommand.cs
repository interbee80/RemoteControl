using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Вид курсора (<see cref="Enums.CommandType.VideoCursorShape"/>, сервер → клиент).
/// Данные: <c>[u16 cursorType][u8 flags][u16 hotspotX][u16 hotspotY][u32 длина][PNG]</c>.
/// </summary>
/// <remarks>
/// Вид и координаты — разные команды и не смешиваются: здесь только форма, координаты
/// приходят <see cref="VideoCursorUpdateCommand"/>.
/// <para>
/// Для стандартного вида (<see cref="CursorType"/> кроме <see cref="CursorType.None"/>)
/// изображение не передаётся вовсе: клиент рисует такой курсор своим системным, поэтому на
/// старте, до первого сообщения от сервера, он показывает обычную стрелку — картинка не
/// нужна, задержки нет. Изображение (PNG) обязательно только для нестандартной формы,
/// которую система не знает.
/// </para>
/// </remarks>
public sealed class VideoCursorShapeCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(VideoCursorShapeCommand).GetProperty(nameof(CursorType)),
        typeof(VideoCursorShapeCommand).GetProperty(nameof(Flags)),
        typeof(VideoCursorShapeCommand).GetProperty(nameof(HotspotX)),
        typeof(VideoCursorShapeCommand).GetProperty(nameof(HotspotY)),
        typeof(VideoCursorShapeCommand).GetProperty(nameof(Png)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private VideoCursorShapeCommand()
    {
    }

    /// <param name="cursorType">Вид курсора.</param>
    /// <param name="hotspotX">Точка привязки по горизонтали внутри изображения.</param>
    /// <param name="hotspotY">Точка привязки по вертикали внутри изображения.</param>
    /// <param name="png">Изображение PNG; нужно только для нестандартного вида.</param>
    public VideoCursorShapeCommand(CursorType cursorType, int hotspotX = 0, int hotspotY = 0,
        ReadOnlyMemory<byte> png = default)
    {
        if (hotspotX is < 0 or > ushort.MaxValue || hotspotY is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(hotspotX), $"{hotspotX},{hotspotY}",
                $"Точка привязки должна быть в пределах 0…{ushort.MaxValue}.");
        }

        CursorType = cursorType;
        HotspotX = (ushort)hotspotX;
        HotspotY = (ushort)hotspotY;
        Png = png.ToArray();
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoCursorShape;

    /// <summary>Вид курсора.</summary>
    public CursorType CursorType { get; private set; }

    /// <summary>Зарезервировано под флаги вида: сейчас всегда 0.</summary>
    public byte Flags { get; private set; }

    /// <summary>Точка привязки по горизонтали.</summary>
    public ushort HotspotX { get; private set; }

    /// <summary>Точка привязки по вертикали.</summary>
    public ushort HotspotY { get; private set; }

    /// <summary>Изображение PNG или пустой массив для стандартного вида.</summary>
    public byte[] Png { get; private set; } = [];

    /// <summary>Клиент сможет нарисовать курсор своим системным, без картинки.</summary>
    public bool IsStandard => IsSystemCursor(CursorType);

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
        => IsSystemCursor(CursorType) || Png.Length > 0
            ? null
            : "для нестандартного вида курсора нужно изображение: система такой вид не знает";

    /// <summary>
    /// Вид известен системе: это стандартный курсор. Всё остальное (в том числе значение,
    /// которого эта версия не знает) требует картинки.
    /// </summary>
    private static bool IsSystemCursor(CursorType cursorType)
        => cursorType != CursorType.None && Enum.IsDefined(cursorType);

    public override string ToString()
        => IsStandard
            ? $"курсор: вид {CursorType} (системный)"
            : $"курсор: нестандартный вид, {Png.Length} байт, привязка {HotspotX},{HotspotY}";
}
