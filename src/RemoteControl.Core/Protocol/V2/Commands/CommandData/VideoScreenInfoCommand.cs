using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Геометрия потока видео (<see cref="Enums.CommandType.VideoScreenInfo"/>, сервер → клиент).
/// Данные: <c>[u16 geometryId][u8 monitorIndex][u8 desktopKind]
/// [u32 sourceX][u32 sourceY][u32 sourceWidth][u32 sourceHeight]
/// [u32 imageWidth][u32 imageHeight][f64 scale][u32 flags][строка desktopName]</c>.
/// </summary>
/// <remarks>
/// Уходит при привязке видео-соединения и при любом изменении: изменились размер или
/// координаты мониторов, сменился монитор, начался UAC или экран входа. В кадрах геометрии
/// поэтому нет — она не повторяется в каждом сообщении, а меняется только вместе с
/// <c>geometryId</c>, по которому тайлы чужого поколения отбрасываются.
/// </remarks>
public sealed class VideoScreenInfoCommand : BaseCommandData
{
    /// <summary>Значение <c>monitorIndex</c>: весь виртуальный стол, все мониторы сразу.</summary>
    public const int AllMonitors = 255;

    /// <param name="geometryId">Номер поколения геометрии (0…65535).</param>
    /// <param name="monitorIndex">Индекс монитора или <see cref="AllMonitors"/>.</param>
    /// <param name="desktopKind">Какой рабочий стол захватывается.</param>
    /// <param name="sourceX">Левая граница области на виртуальном рабочем столе.</param>
    /// <param name="sourceY">Верхняя граница области на виртуальном рабочем столе.</param>
    /// <param name="sourceWidth">Ширина области захвата в пикселях рабочего стола.</param>
    /// <param name="sourceHeight">Высота области захвата в пикселях рабочего стола.</param>
    /// <param name="imageWidth">Ширина кодируемого изображения после масштаба.</param>
    /// <param name="imageHeight">Высота кодируемого изображения после масштаба.</param>
    /// <param name="scale">Масштаб изображения относительно области захвата (0…1).</param>
    /// <param name="desktopName">Имя рабочего стола Windows: «Default», «Winlogon» и т. п.</param>
    public VideoScreenInfoCommand(int geometryId, int monitorIndex, DesktopKind desktopKind,
        int sourceX, int sourceY, int sourceWidth, int sourceHeight,
        int imageWidth, int imageHeight, double scale, string desktopName)
    {
        if (geometryId is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(geometryId), geometryId,
                $"Номер геометрии должен быть в пределах 0…{ushort.MaxValue}.");
        }

        if (monitorIndex is < 0 or > AllMonitors)
        {
            throw new ArgumentOutOfRangeException(nameof(monitorIndex), monitorIndex,
                $"Индекс монитора должен быть в пределах 0…{AllMonitors}.");
        }

        if (sourceWidth <= 0 || sourceHeight <= 0 || imageWidth <= 0 || imageHeight <= 0)
        {
            throw new ArgumentException("Размеры области и изображения должны быть положительными.");
        }

        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "Масштаб должен быть положительным числом.");
        }

        GeometryId = geometryId;
        MonitorIndex = monitorIndex;
        DesktopKind = desktopKind;
        SourceX = sourceX;
        SourceY = sourceY;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        Scale = scale;
        DesktopName = desktopName ?? string.Empty;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoScreenInfo;

    /// <summary>Номер поколения геометрии.</summary>
    public int GeometryId { get; }

    /// <summary>Индекс монитора или <see cref="AllMonitors"/>.</summary>
    public int MonitorIndex { get; }

    /// <summary>Какой рабочий стол захватывается.</summary>
    public DesktopKind DesktopKind { get; }

    public int SourceX { get; }

    public int SourceY { get; }

    public int SourceWidth { get; }

    public int SourceHeight { get; }

    public int ImageWidth { get; }

    public int ImageHeight { get; }

    /// <summary>Масштаб изображения относительно области захвата.</summary>
    public double Scale { get; }

    /// <summary>Имя рабочего стола Windows.</summary>
    public string DesktopName { get; }

    /// <summary>Захватывается ли весь виртуальный стол.</summary>
    public bool IsAllMonitors => MonitorIndex == AllMonitors;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteUInt16((ushort)GeometryId);
        writer.WriteByte((byte)MonitorIndex);
        writer.WriteByte((byte)DesktopKind);
        writer.WriteUInt32((uint)SourceX);
        writer.WriteUInt32((uint)SourceY);
        writer.WriteUInt32((uint)SourceWidth);
        writer.WriteUInt32((uint)SourceHeight);
        writer.WriteUInt32((uint)ImageWidth);
        writer.WriteUInt32((uint)ImageHeight);
        writer.WriteDouble(Scale);
        writer.WriteUInt32(0); // резерв под флаги геометрии
        writer.WriteString(DesktopName);
        return writer.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out VideoScreenInfoCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadUInt16(out var geometryId) ||
            !reader.TryReadByte(out var monitorIndex) ||
            !reader.TryReadByte(out var desktopKind) ||
            !reader.TryReadUInt32(out var sourceX) ||
            !reader.TryReadUInt32(out var sourceY) ||
            !reader.TryReadUInt32(out var sourceWidth) ||
            !reader.TryReadUInt32(out var sourceHeight) ||
            !reader.TryReadUInt32(out var imageWidth) ||
            !reader.TryReadUInt32(out var imageHeight) ||
            !reader.TryReadDouble(out var scale) ||
            !reader.TryReadUInt32(out _) ||
            !reader.TryReadString(out var desktopName))
        {
            error = "геометрия видео обрезана или имеет неверную длину";
            return false;
        }

        if (sourceWidth == 0 || sourceHeight == 0 || imageWidth == 0 || imageHeight == 0 ||
            sourceWidth > int.MaxValue || sourceHeight > int.MaxValue ||
            imageWidth > int.MaxValue || imageHeight > int.MaxValue ||
            sourceX > int.MaxValue || sourceY > int.MaxValue)
        {
            error = "геометрия видео содержит недопустимые размеры";
            return false;
        }

        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
        {
            error = "геометрия видео содержит недопустимый масштаб";
            return false;
        }

        reader.SkipRemaining();
        command = new VideoScreenInfoCommand(geometryId, monitorIndex, (DesktopKind)desktopKind,
            (int)sourceX, (int)sourceY, (int)sourceWidth, (int)sourceHeight,
            (int)imageWidth, (int)imageHeight, scale, desktopName);
        return true;
    }

    public override string ToString()
        => $"экран: геометрия {GeometryId}, {ImageWidth}×{ImageHeight} (область {SourceX},{SourceY} " +
           $"{SourceWidth}×{SourceHeight}, масштаб {Scale:0.##}), {DesktopName}" +
           (IsAllMonitors ? ", все мониторы" : $", монитор {MonitorIndex}");
}
