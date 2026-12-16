using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Video;

/// <summary>Кодирование прямоугольников кадра в JPEG (GDI+) с управляемым качеством.</summary>
public static class JpegEncoder
{
    private static readonly ImageCodecInfo? Codec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static readonly Dictionary<int, EncoderParameters> QualityCache = new();
    private static readonly object Gate = new();

    public static bool IsAvailable => Codec is not null;

    /// <summary>Кодирует область исходного изображения в JPEG.</summary>
    public static byte[] EncodeRegion(Bitmap source, Rectangle region, int quality)
    {
        var rect = Rectangle.Intersect(new Rectangle(0, 0, source.Width, source.Height), region);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return [];
        }

        using var tile = source.Clone(rect, PixelFormat.Format24bppRgb);
        using var stream = new MemoryStream(Math.Max(4096, rect.Width * rect.Height / 4));
        tile.Save(stream, Codec!, GetParameters(quality));
        return stream.ToArray();
    }

    /// <summary>Кодирует всё изображение целиком (используется для опорных кадров).</summary>
    public static byte[] EncodeWhole(Bitmap source, int quality)
    {
        using var stream = new MemoryStream(source.Width * source.Height / 4);
        source.Save(stream, Codec!, GetParameters(quality));
        return stream.ToArray();
    }

    private static EncoderParameters GetParameters(int quality)
    {
        var clamped = Math.Clamp(quality, 10, 95);
        lock (Gate)
        {
            if (!QualityCache.TryGetValue(clamped, out var parameters))
            {
                parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)clamped);
                QualityCache[clamped] = parameters;
            }

            return parameters;
        }
    }

    /// <summary>Масштабирование изображения в отдельный буфер (для смены разрешения на лету).</summary>
    public static void ScaleInto(Bitmap source, Bitmap destination)
    {
        using var graphics = Graphics.FromImage(destination);
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.DrawImage(source, new Rectangle(0, 0, destination.Width, destination.Height),
            new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
    }

    public static string? DescribeAvailability() =>
        Codec is null ? "JPEG-кодек GDI+ недоступен в системе." : null;

    public static void LogAvailability()
    {
        var problem = DescribeAvailability();
        if (problem is not null)
        {
            Log.Error(problem, nameof(JpegEncoder));
        }
    }
}
