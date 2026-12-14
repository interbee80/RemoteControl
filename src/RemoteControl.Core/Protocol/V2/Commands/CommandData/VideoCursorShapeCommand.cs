using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Вид курсора (<see cref="Enums.CommandType.VideoCursorShape"/>, сервер → клиент).
/// Данные: <c>[u8 cursorType][u8 flags][u16 hotspotX][u16 hotspotY][u32 dataLength][PNG]</c>.
/// </summary>
/// <remarks>
/// Вид и координаты — разные команды и не смешиваются: здесь только форма, координаты
/// приходят <see cref="VideoCursorUpdateCommand"/>.
/// <para>
/// Для стандартного вида (<see cref="CursorType"/> кроме <see cref="CursorType.None"/>)
/// изображение не передаётся вовсе: клиент рисует такой курсор своим системным, поэтому на
/// старте, до первого сообщения от сервера, он показывает обычную стрелку — картинка не
/// нужна, задержки нет. Изображение (PNG) обязательно только для
/// <see cref="CursorType.None"/> — нестандартной формы, которую система не знает.
/// </para>
/// </remarks>
public sealed class VideoCursorShapeCommand : BaseCommandData
{
    /// <param name="cursorType">Вид курсора.</param>
    /// <param name="hotspotX">Точка привязки по горизонтали внутри изображения.</param>
    /// <param name="hotspotY">Точка привязки по вертикали внутри изображения.</param>
    /// <param name="png">Изображение PNG; нужно только для <see cref="CursorType.None"/>.</param>
    public VideoCursorShapeCommand(CursorType cursorType, int hotspotX = 0, int hotspotY = 0,
        ReadOnlyMemory<byte> png = default)
    {
        if (hotspotX is < 0 or > ushort.MaxValue || hotspotY is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(hotspotX), $"{hotspotX},{hotspotY}",
                $"Точка привязки должна быть в пределах 0…{ushort.MaxValue}.");
        }

        if (!IsSystemCursor(cursorType) && png.IsEmpty)
        {
            throw new ArgumentException(
                "Для нестандартного вида курсора нужно изображение: система такой вид не знает.",
                nameof(png));
        }

        CursorType = cursorType;
        HotspotX = hotspotX;
        HotspotY = hotspotY;
        Png = png;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoCursorShape;

    /// <summary>Вид курсора.</summary>
    public CursorType CursorType { get; }

    /// <summary>Точка привязки по горизонтали.</summary>
    public int HotspotX { get; }

    /// <summary>Точка привязки по вертикали.</summary>
    public int HotspotY { get; }

    /// <summary>Изображение PNG или пусто для стандартного вида.</summary>
    public ReadOnlyMemory<byte> Png { get; }

    /// <summary>Клиент сможет нарисовать курсор своим системным, без картинки.</summary>
    public bool IsStandard => IsSystemCursor(CursorType);

    /// <summary>
    /// Вид известен системе: либо это стандартный курсор, либо значение просто не опознано —
    /// в обоих случаях клиенту нужна картинка.
    /// </summary>
    private static bool IsSystemCursor(CursorType cursorType)
        => cursorType != CursorType.None && Enum.IsDefined(cursorType);

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteByte((byte)CursorType);
        writer.WriteByte(0); // резерв под флаги вида
        writer.WriteUInt16((ushort)HotspotX);
        writer.WriteUInt16((ushort)HotspotY);
        writer.WriteUInt32((uint)Png.Length);
        writer.WriteBytesRaw(Png.Span);
        return writer.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoCursorShapeCommand? command,
        out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadByte(out var rawType) || !reader.TryReadByte(out _) ||
            !reader.TryReadUInt16(out var hotspotX) || !reader.TryReadUInt16(out var hotspotY) ||
            !reader.TryReadUInt32(out var length))
        {
            error = "вид курсора обрезан";
            return false;
        }

        if (length > (uint)reader.Remaining)
        {
            error = $"вид курсора: изображение {length} байт, а пришло {reader.Remaining}";
            return false;
        }

        var cursorType = (CursorType)rawType;

        // Неизвестное значение типа — не ошибка: клиент нарисует по картинке, как для None.
        if (!IsSystemCursor(cursorType) && length == 0)
        {
            error = "вид курсора: нестандартный вид пришёл без изображения";
            return false;
        }

        if (!reader.TryReadRaw((int)length, out var png))
        {
            error = "вид курсора: изображение обрезано";
            return false;
        }

        reader.SkipRemaining();
        command = new VideoCursorShapeCommand(cursorType, hotspotX, hotspotY, png.ToArray());
        return true;
    }

    public override string ToString()
        => IsStandard
            ? $"курсор: вид {CursorType} (системный)"
            : $"курсор: нестандартный вид, {Png.Length} байт, привязка {HotspotX},{HotspotY}";
}
