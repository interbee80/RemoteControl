using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Координаты курсора (<see cref="Enums.CommandType.VideoCursorUpdate"/>, сервер → клиент).
/// Данные: <c>[u16 x][u16 y][u8 видим]</c> — 5 байт.
/// </summary>
/// <remarks>
/// Координаты и вид курсора — разные команды: вид меняется редко, координаты — часто
/// (по умолчанию 10 раз в секунду, настраивается полем <c>CursorRate</c>).
/// Пока от сервера не пришло ни одной такой команды, курсор считается в точке (0,0).
/// </remarks>
public sealed class VideoCursorUpdateCommand : BaseCommandData
{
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
    public ushort X { get; }

    /// <summary>Вертикаль, нормализовано.</summary>
    public ushort Y { get; }

    /// <summary>Курсор виден.</summary>
    public bool Visible { get; }

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteUInt16(X);
        writer.WriteUInt16(Y);
        writer.WriteByte((byte)(Visible ? 1 : 0));
        return writer.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoCursorUpdateCommand? command,
        out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadUInt16(out var x) || !reader.TryReadUInt16(out var y) ||
            !reader.TryReadByte(out var visible))
        {
            error = "координаты курсора обрезаны";
            return false;
        }

        reader.SkipRemaining();
        command = new VideoCursorUpdateCommand(x, y, visible != 0);
        return true;
    }

    public override string ToString()
        => Visible ? $"курсор {X},{Y}" : $"курсор скрыт ({X},{Y})";
}
