using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Тайл кадра видео (<see cref="Enums.CommandType.VideoFrameTile"/>, сервер → клиент).
/// Заголовок — 32 байта, затем данные изображения:
/// <code>
///  0  u32 frameId
///  4  u16 format      VideoTileFormat (перечисления на проводе — u16)
///  6  u16 geometryId
///  8  u32 x
/// 12  u32 y
/// 16  u32 width
/// 20  u32 height
/// 24  u32 dataLength
/// 28  u32 reserved    под расширение: заголовок зафиксирован в 32 байта
/// </code>
/// </summary>
/// <remarks>
/// Контрольной суммы нет: канал — TCP, порча байт означала бы аварию TLS, а не повод для
/// собственной проверки. Заголовок зафиксирован в 32 байта, чтобы новые поля можно было
/// вводить в зарезервированную часть, не меняя раскладку.
/// </remarks>
public sealed class VideoFrameTileCommand : BaseCommandData
{
    /// <summary>Размер заголовка тайла.</summary>
    public const int HeaderBytes = 32;

    /// <summary>Предел стороны тайла — защита от мусора в заголовке.</summary>
    public const int MaxSide = 32768;

    public VideoFrameTileCommand(int frameId, VideoTileFormat format, int geometryId,
        int x, int y, int width, int height, ReadOnlyMemory<byte> imageData)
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

        if (x < 0 || y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(x), $"{x},{y}", "Координаты тайла не могут быть отрицательными.");
        }

        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}×{height}",
                $"Стороны тайла должны быть в пределах 1…{MaxSide}.");
        }

        if (imageData.IsEmpty)
        {
            throw new ArgumentException("Тайл без данных изображения.", nameof(imageData));
        }

        FrameId = frameId;
        Format = format;
        GeometryId = geometryId;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        ImageData = imageData;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoFrameTile;

    /// <summary>Номер кадра, к которому относится тайл.</summary>
    public int FrameId { get; }

    /// <summary>Формат данных изображения.</summary>
    public VideoTileFormat Format { get; }

    /// <summary>Поколение геометрии: тайл чужого поколения отбрасывается.</summary>
    public int GeometryId { get; }

    public int X { get; }

    public int Y { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Закодированное изображение прямоугольника.</summary>
    public ReadOnlyMemory<byte> ImageData { get; }

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var data = new byte[HeaderBytes + ImageData.Length];
        var header = data.AsSpan(0, HeaderBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)FrameId);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)Format);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)GeometryId);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[8..], (uint)X);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[12..], (uint)Y);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)Width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)Height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)ImageData.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[28..], 0);
        ImageData.Span.CopyTo(data.AsSpan(HeaderBytes));
        return data;
    }

    /// <summary>
    /// Разбирает данные команды. Неудачный разбор учитывается в метриках как «не разобрана»:
    /// иначе кривые данные терялись бы молча.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoFrameTileCommand? command, out string? error)
    {
        if (TryDecodeCore(data, out command, out error))
        {
            return true;
        }

        RemoteControlMetrics.RecordCommand(Enums.CommandType.VideoFrameTile, CommandFlow.Failed, data.Length);
        return false;
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> data, out VideoFrameTileCommand? command, out string? error)
    {
        command = null;
        error = null;

        if (data.Length < HeaderBytes)
        {
            error = "тайл видео короче заголовка";
            return false;
        }

        var header = data[..HeaderBytes];
        var frameId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header);
        var format = (VideoTileFormat)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        var geometryId = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        var x = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var y = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);

        if (length > (uint)(data.Length - HeaderBytes))
        {
            error = $"тайл видео: данных {length} байт, а пришло {data.Length - HeaderBytes}";
            return false;
        }

        if (frameId > int.MaxValue || x > int.MaxValue || y > int.MaxValue ||
            width is 0 or > MaxSide || height is 0 or > MaxSide || length == 0)
        {
            error = $"тайл видео недопустим: кадр {frameId}, {x},{y} {width}×{height}, {length} байт";
            return false;
        }

        if (format == VideoTileFormat.Unknown)
        {
            error = "тайл видео в неизвестном формате";
            return false;
        }

        command = new VideoFrameTileCommand((int)frameId, format, geometryId, (int)x, (int)y,
            (int)width, (int)height, data.Slice(HeaderBytes, (int)length).ToArray());
        return true;
    }

    public override string ToString()
        => $"тайл кадра {FrameId}: {X},{Y} {Width}×{Height}, {Format}, {ImageData.Length} байт, " +
           $"геометрия {GeometryId}";
}
