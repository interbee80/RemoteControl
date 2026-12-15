using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Тайл кадра видео (<see cref="Enums.CommandType.VideoFrameTile"/>, сервер → клиент).
/// Заголовок — 32 байта, затем данные изображения:
/// <code>
///  0  u32 frameId
///  4  u16 format      VideoTileFormat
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
/// Раскладка фиксированная, а данные идут в конце — поэтому поля не описываются списком:
/// сборка и разбор переопределены. Контрольной суммы нет: канал TCP, порча байт означала бы
/// аварию TLS, а не повод для собственной проверки.
/// </remarks>
public sealed class VideoFrameTileCommand : BaseCommandData
{
    /// <summary>Размер заголовка тайла.</summary>
    public const int HeaderBytes = 32;

    /// <summary>Предел стороны тайла — защита от мусора в заголовке.</summary>
    public const int MaxSide = 32768;

    /// <summary>Для разбора: поля заполняет <see cref="TryReadFields"/>.</summary>
    private VideoFrameTileCommand()
    {
    }

    public VideoFrameTileCommand(int frameId, VideoTileFormat format, int geometryId,
        int x, int y, int width, int height, ReadOnlyMemory<byte> imageData)
    {
        FrameId = frameId;
        Format = format;
        GeometryId = (ushort)geometryId;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        ImageData = imageData;
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    /// <summary>Раскладка зависит от содержимого — поля описываются вручную.</summary>
    protected override PropertyInfo?[]? Schema => null;

    public override CommandType CommandType => Enums.CommandType.VideoFrameTile;

    /// <summary>Номер кадра, к которому относится тайл.</summary>
    public int FrameId { get; private set; }

    /// <summary>Формат данных изображения.</summary>
    public VideoTileFormat Format { get; private set; }

    /// <summary>Поколение геометрии: тайл чужого поколения отбрасывается.</summary>
    public ushort GeometryId { get; private set; }

    public int X { get; private set; }

    public int Y { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Закодированное изображение прямоугольника.</summary>
    public ReadOnlyMemory<byte> ImageData { get; private set; }

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var data = new byte[HeaderBytes + ImageData.Length];
        var header = data.AsSpan(0, HeaderBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)FrameId);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)Format);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header[6..], GeometryId);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[8..], (uint)X);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[12..], (uint)Y);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)Width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)Height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)ImageData.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[28..], 0);
        ImageData.Span.CopyTo(data.AsSpan(HeaderBytes));
        return data;
    }

    /// <inheritdoc />
    protected override bool TryReadFields(ref CommandReader reader, out string? error)
    {
        error = null;

        if (!reader.TryReadUInt32(out var frameId) || !reader.TryReadUInt16(out var format) ||
            !reader.TryReadUInt16(out var geometryId) ||
            !reader.TryReadUInt32(out var x) || !reader.TryReadUInt32(out var y) ||
            !reader.TryReadUInt32(out var width) || !reader.TryReadUInt32(out var height) ||
            !reader.TryReadUInt32(out var length) || !reader.TryReadUInt32(out _))
        {
            error = "тайл видео короче заголовка";
            return false;
        }

        if (frameId > int.MaxValue || x > int.MaxValue || y > int.MaxValue)
        {
            error = $"тайл видео недопустим: кадр {frameId}, {x},{y}";
            return false;
        }

        if (length > (uint)reader.Remaining)
        {
            error = $"тайл видео: данных {length} байт, а пришло {reader.Remaining}";
            return false;
        }

        if (!reader.TryReadRaw((int)length, out var imageData))
        {
            error = "тайл видео: данные обрезаны";
            return false;
        }

        FrameId = (int)frameId;
        Format = (VideoTileFormat)format;
        GeometryId = geometryId;
        X = (int)x;
        Y = (int)y;
        Width = (int)Math.Min(width, int.MaxValue);
        Height = (int)Math.Min(height, int.MaxValue);
        ImageData = imageData.ToArray();

        reader.SkipRemaining();
        return true;
    }

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (FrameId < 0)
        {
            return "номер кадра не может быть отрицательным";
        }

        if (X < 0 || Y < 0)
        {
            return "координаты тайла не могут быть отрицательными";
        }

        if (Width is <= 0 or > MaxSide || Height is <= 0 or > MaxSide)
        {
            return $"стороны тайла должны быть в пределах 1…{MaxSide}, получено {Width}×{Height}";
        }

        if (ImageData.IsEmpty)
        {
            return "тайл без данных изображения";
        }

        if (Format == VideoTileFormat.Unknown)
        {
            return "тайл видео в неизвестном формате";
        }

        return null;
    }

    public override string ToString()
        => $"тайл кадра {FrameId}: {X},{Y} {Width}×{Height}, {Format}, {ImageData.Length} байт, " +
           $"геометрия {GeometryId}";
}
