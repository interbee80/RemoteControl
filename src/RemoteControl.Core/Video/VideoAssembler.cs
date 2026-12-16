using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Video;

/// <summary>
/// Сборка изображения на стороне клиента: декодирует JPEG-прямоугольники
/// в общий буфер BGRA (совместим с WPF Bgra32 и с GDI+).
/// </summary>
public sealed class VideoAssembler : IDisposable
{
    private byte[] _buffer = [];
    private Bitmap? _scratch;
    private Graphics? _scratchGraphics;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * 4;

    /// <summary>Буфер кадра BGRA, построчно сверху вниз.</summary>
    public ReadOnlySpan<byte> Pixels => _buffer.AsSpan(0, Stride * Height);

    /// <summary>
    /// Внутренний массив пикселей (BGRA). Позволяет отрисовывать кадр без копирования —
    /// например, в WriteableBitmap.WritePixels.
    /// </summary>
    public byte[] RawBuffer => _buffer;

    /// <summary>Счётчик применённых кадров (для UI-триггера перерисовки).</summary>
    public long Version { get; private set; }

    public int SourceX { get; private set; }
    public int SourceY { get; private set; }
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public double Scale { get; private set; } = 1.0;

    /// <summary>Прямоугольники, обновлённые последним кадром.</summary>
    public IReadOnlyList<Rectangle> LastUpdatedRegions => _lastRegions;

    private readonly List<Rectangle> _lastRegions = new(32);

    /// <summary>
    /// Разбирает и применяет пакет VideoFrame.
    /// Возвращает false, если пакет некорректен.
    /// </summary>
    public bool Apply(ReadOnlySpan<byte> payload)
    {
        var reader = new VideoFrameReader(payload);
        if (!reader.ReadHeader())
        {
            Log.Debug("Видеокадр: некорректный заголовок", nameof(VideoAssembler));
            return false;
        }

        if (reader.ImageWidth <= 0 || reader.ImageHeight <= 0)
        {
            return false;
        }

        var resized = EnsureSize(reader.ImageWidth, reader.ImageHeight,
            (reader.Flags & VideoFramePacket.VideoFlags.GeometryChanged) != 0 ||
            (reader.Flags & VideoFramePacket.VideoFlags.KeyFrame) != 0);

        SourceX = reader.SourceX;
        SourceY = reader.SourceY;
        SourceWidth = reader.SourceWidth;
        SourceHeight = reader.SourceHeight;
        Scale = reader.Scale;

        _lastRegions.Clear();

        if (resized)
        {
            // Полный кадр: очищаем, чтобы не осталось артефактов.
            Array.Clear(_buffer, 0, Stride * Height);
        }

        for (var i = 0; i < reader.TileCount; i++)
        {
            if (!reader.TryReadTile(out var tile))
            {
                break;
            }

            if (ApplyTile(tile))
            {
                _lastRegions.Add(new Rectangle(tile.X, tile.Y, tile.Width, tile.Height));
            }
        }

        if (_lastRegions.Count == 0 && !resized)
        {
            return true;
        }

        Version++;
        return true;
    }

    public bool EnsureSize(int width, int height, bool reset)
    {
        if (width == Width && height == Height && !reset && _buffer.Length > 0)
        {
            return false;
        }

        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        var required = Stride * Height;
        if (_buffer.Length != required)
        {
            _buffer = new byte[required];
        }
        else if (reset)
        {
            Array.Clear(_buffer);
        }

        return true;
    }

    private bool ApplyTile(EncodedTile tile)
    {
        var rect = Rectangle.Intersect(new Rectangle(0, 0, Width, Height),
            new Rectangle(tile.X, tile.Y, tile.Width, tile.Height));
        if (rect.Width <= 0 || rect.Height <= 0 || tile.DataLength == 0)
        {
            return false;
        }

        try
        {
            using var stream = new MemoryStream(tile.Data, writable: false);
            using var bitmap = new Bitmap(stream);
            BlitInto(bitmap, rect);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"Не удалось декодировать тайл {rect}: {ex.Message}", nameof(VideoAssembler));
            return false;
        }
    }

    /// <summary>Копирование декодированного JPEG в буфер кадра.</summary>
    private void BlitInto(Bitmap source, Rectangle destination)
    {
        var info = new BitmapData();
        try
        {
            var data = source.LockBits(new Rectangle(0, 0, source.Width, source.Height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppRgb);
            info = data;
            var sourceStride = data.Stride;
            var copyWidth = Math.Min(destination.Width, source.Width);
            var copyHeight = Math.Min(destination.Height, source.Height);
            for (var row = 0; row < copyHeight; row++)
            {
                var sourceRow = data.Scan0 + (row * sourceStride);
                var destinationOffset = ((destination.Y + row) * Stride) + (destination.X * 4);
                Marshal.Copy(sourceRow, _buffer, destinationOffset, copyWidth * 4);
            }

            source.UnlockBits(data);
            info = null!;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or NotSupportedException)
        {
            // Запасной путь: конвертация через GDI+ в 32bpp.
            if (info is not null)
            {
                try
                {
                    source.UnlockBits(info);
                }
                catch
                {
                    // ignore
                }
            }

            BlitViaGraphics(source, destination);
        }
    }

    private void BlitViaGraphics(Bitmap source, Rectangle destination)
    {
        _scratch ??= new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        _scratchGraphics ??= Graphics.FromImage(_scratch);
        _scratchGraphics.DrawImage(source, destination);
        CopyScratchRegion(destination);
    }

    private void CopyScratchRegion(Rectangle region)
    {
        if (_scratch is null)
        {
            return;
        }

        var data = _scratch.LockBits(new Rectangle(0, 0, _scratch.Width, _scratch.Height), ImageLockMode.ReadOnly,
            PixelFormat.Format32bppRgb);
        try
        {
            for (var row = 0; row < region.Height; row++)
            {
                var sourceRow = data.Scan0 + ((region.Y + row) * data.Stride);
                var destinationOffset = ((region.Y + row) * Stride) + (region.X * 4);
                Marshal.Copy(sourceRow, _buffer, destinationOffset, region.Width * 4);
            }
        }
        finally
        {
            _scratch.UnlockBits(data);
        }
    }

    /// <summary>Снимок текущего изображения (для сохранения скриншота).</summary>
    public Bitmap? ToBitmap()
    {
        if (_buffer.Length == 0)
        {
            return null;
        }

        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly,
            PixelFormat.Format32bppRgb);
        try
        {
            for (var row = 0; row < Height; row++)
            {
                var destination = data.Scan0 + (row * data.Stride);
                Marshal.Copy(_buffer, row * Stride, destination, Stride);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap;
    }

    public void Dispose()
    {
        _scratchGraphics?.Dispose();
        _scratch?.Dispose();
        _scratchGraphics = null;
        _scratch = null;
        _buffer = [];
    }
}
