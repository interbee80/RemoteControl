using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Начало кадра видео (<see cref="Enums.CommandType.VideoFrameBegin"/>, сервер → клиент).
/// Данные: <c>[u32 frameId][u16 флаги][u16 geometryId][u32 tileCount][u32 totalBytes]</c>.
/// </summary>
/// <remarks>
/// Кадр — это начало плюс <see cref="VideoFrameTileCommand"/> по числу <see cref="TileCount"/>.
/// Клиент рисует тайлы сразу, а «кадр собран» понимает по счётчику; если пришло новое начало
/// с другим <c>frameId</c>, остаток старого кадра считается брошенным. Отдельного «конца
/// кадра» поэтому нет.
/// </remarks>
public sealed class VideoFrameBeginCommand : BaseCommandData
{
    /// <summary>Разумный предел числа тайлов в кадре — защита от мусора в счётчике.</summary>
    public const int MaxTiles = 4096;

    public VideoFrameBeginCommand(int frameId, VideoFrameFlags flags, int geometryId, int tileCount,
        int totalBytes)
    {
        if (frameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), frameId, "Номер кадра не может быть отрицательным.");
        }

        if (geometryId is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(geometryId), geometryId,
                $"Номер геометрии должен быть в пределах 0…{ushort.MaxValue}.");
        }

        if (tileCount is < 0 or > MaxTiles)
        {
            throw new ArgumentOutOfRangeException(nameof(tileCount), tileCount,
                $"Число тайлов должно быть в пределах 0…{MaxTiles}.");
        }

        if (totalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), totalBytes,
                "Объём кадра не может быть отрицательным.");
        }

        FrameId = frameId;
        Flags = flags;
        GeometryId = geometryId;
        TileCount = tileCount;
        TotalBytes = totalBytes;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoFrameBegin;

    /// <summary>Номер кадра, монотонно растёт.</summary>
    public int FrameId { get; }

    /// <summary>Флаги кадра: опорный, сменилась геометрия.</summary>
    public VideoFrameFlags Flags { get; }

    /// <summary>Поколение геометрии, к которому относится кадр.</summary>
    public int GeometryId { get; }

    /// <summary>Сколько тайлов будет в этом кадре.</summary>
    public int TileCount { get; }

    /// <summary>Сколько байт данных во всём кадре (для метрик и оценки отставания).</summary>
    public int TotalBytes { get; }

    /// <summary>Полный кадр — клиент очищает буфер перед наложением тайлов.</summary>
    public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteUInt32((uint)FrameId);
        writer.WriteUInt16((ushort)Flags);
        writer.WriteUInt16((ushort)GeometryId);
        writer.WriteUInt32((uint)TileCount);
        writer.WriteUInt32((uint)TotalBytes);
        return writer.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoFrameBeginCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadUInt32(out var frameId) ||
            !reader.TryReadUInt16(out var flags) ||
            !reader.TryReadUInt16(out var geometryId) ||
            !reader.TryReadUInt32(out var tileCount) ||
            !reader.TryReadUInt32(out var totalBytes))
        {
            error = "начало кадра видео обрезано";
            return false;
        }

        if (frameId > int.MaxValue || tileCount > MaxTiles)
        {
            error = $"начало кадра видео недопустимо: кадр {frameId}, тайлов {tileCount}";
            return false;
        }

        reader.SkipRemaining();
        command = new VideoFrameBeginCommand((int)frameId, (VideoFrameFlags)flags, geometryId,
            (int)tileCount, (int)Math.Min(totalBytes, int.MaxValue));
        return true;
    }

    public override string ToString()
        => $"кадр {FrameId}: тайлов {TileCount}, {TotalBytes} байт, геометрия {GeometryId}" +
           (IsKeyFrame ? ", опорный" : string.Empty);
}
