using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Геометрия потока видео (<see cref="Enums.CommandType.VideoScreenInfo"/>, сервер → клиент).
/// Данные: <c>[u16 geometryId][u8 monitorIndex][u16 desktopKind]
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

    private static readonly PropertyInfo?[] Fields =
    [
        typeof(VideoScreenInfoCommand).GetProperty(nameof(GeometryId)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(MonitorIndex)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(DesktopKind)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(SourceX)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(SourceY)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(SourceWidth)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(SourceHeight)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(ImageWidth)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(ImageHeight)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(Scale)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(Flags)),
        typeof(VideoScreenInfoCommand).GetProperty(nameof(DesktopName)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private VideoScreenInfoCommand()
    {
    }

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

        GeometryId = (ushort)geometryId;
        MonitorIndex = (byte)monitorIndex;
        DesktopKind = desktopKind;
        SourceX = sourceX;
        SourceY = sourceY;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        Scale = scale;
        DesktopName = desktopName ?? string.Empty;
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoScreenInfo;

    /// <summary>Номер поколения геометрии.</summary>
    public ushort GeometryId { get; private set; }

    /// <summary>Индекс монитора или <see cref="AllMonitors"/>.</summary>
    public byte MonitorIndex { get; private set; }

    /// <summary>Какой рабочий стол захватывается.</summary>
    public DesktopKind DesktopKind { get; private set; }

    public int SourceX { get; private set; }

    public int SourceY { get; private set; }

    public int SourceWidth { get; private set; }

    public int SourceHeight { get; private set; }

    public int ImageWidth { get; private set; }

    public int ImageHeight { get; private set; }

    /// <summary>Масштаб изображения относительно области захвата.</summary>
    public double Scale { get; private set; }

    /// <summary>Имя рабочего стола Windows.</summary>
    public string DesktopName { get; private set; } = string.Empty;

    /// <summary>Зарезервировано под флаги геометрии: сейчас всегда 0.</summary>
    public uint Flags { get; private set; }

    /// <summary>Захватывается ли весь виртуальный стол.</summary>
    public bool IsAllMonitors => MonitorIndex == AllMonitors;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (SourceX < 0 || SourceY < 0)
        {
            return "координаты области захвата не могут быть отрицательными";
        }

        if (SourceWidth <= 0 || SourceHeight <= 0 || ImageWidth <= 0 || ImageHeight <= 0)
        {
            return "размеры области и изображения должны быть положительными";
        }

        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale))
        {
            return "масштаб должен быть положительным числом";
        }

        return null;
    }

    public override string ToString()
        => $"экран: геометрия {GeometryId}, {ImageWidth}×{ImageHeight} (область {SourceX},{SourceY} " +
           $"{SourceWidth}×{SourceHeight}, масштаб {Scale:0.##}), {DesktopName}" +
           (IsAllMonitors ? ", все мониторы" : $", монитор {MonitorIndex}");
}
