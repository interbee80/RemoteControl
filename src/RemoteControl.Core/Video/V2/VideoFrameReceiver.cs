using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;

namespace RemoteControl.Core.Video.V2;

/// <summary>
/// Клиентский приёмник видео для протокола v2: держит буфер BGRA, накладывает тайлы по мере
/// прихода и отбрасывает то, что применять нельзя.
/// </summary>
/// <remarks>
/// Тайлы рисуются сразу, как пришли: кадр может выглядеть «рваным», и это сознательно —
/// показать часть картинки сейчас дешевле, чем ждать кадр целиком. После опорного кадра
/// буфер очищается, поэтому «рваности» предыдущего изображения в нём не остаётся.
/// <para>
/// Отбрасывается: тайл чужого поколения геометрии (<c>geometryId</c> не совпал), тайл кадра,
/// который уже собран или брошен, тайл без предшествующего начала кадра. Ошибка декодирования
/// тоже не портит обмен — тайл пропускается и считается в <see cref="TilesDropped"/>.
/// </para>
/// </remarks>
public sealed class VideoFrameReceiver : IDisposable
{
    private byte[] _buffer = [];
    private int _width;
    private int _height;
    private ushort _geometryId;
    private bool _hasGeometry;
    private int _lastCompleteFrameId = -1;
    private int _currentFrameId = -1;
    private int _expectedTiles;
    private int _receivedTiles;
    private bool _frameActive;

    /// <summary>Ширина изображения, пикселей.</summary>
    public int Width => _width;

    /// <summary>Высота изображения, пикселей.</summary>
    public int Height => _height;

    /// <summary>Длина строки буфера, байт.</summary>
    public int Stride => _width * 4;

    /// <summary>Пиксели BGRA, построчно сверху вниз.</summary>
    public ReadOnlySpan<byte> Pixels => _buffer.Length == 0 || _width == 0
        ? default
        : _buffer.AsSpan(0, Stride * _height);

    /// <summary>Внутренний буфер — чтобы отрисовать кадр без копирования.</summary>
    public byte[] RawBuffer => _buffer;

    /// <summary>Растёт при каждом изменении изображения: по нему перерисовывается экран.</summary>
    public long Version { get; private set; }

    /// <summary>Номер последнего полностью собранного кадра.</summary>
    public int LastCompleteFrameId => _lastCompleteFrameId;

    /// <summary>Поколение геометрии, под которое выделен буфер.</summary>
    public ushort GeometryId => _geometryId;

    /// <summary>
    /// В буфере есть картинка: хотя бы один тайл лёг после выделения буфера. Клиент по этому
    /// признаку не показывает пустой (чёрный) буфер при смене размера экрана.
    /// </summary>
    public bool HasContent { get; private set; }

    /// <summary>Сколько тайлов применено.</summary>
    public long TilesApplied { get; private set; }

    /// <summary>Сколько тайлов отброшено (чужая геометрия, устаревший кадр, ошибка декодирования).</summary>
    public long TilesDropped { get; private set; }

    /// <summary>
    /// Применяет описание экрана: выделяет буфер под размер изображения и сбрасывает состояние
    /// кадров. Возвращает <c>true</c>, если размер изменился.
    /// </summary>
    public bool ApplyGeometry(VideoScreenInfoCommand screen)
    {
        ArgumentNullException.ThrowIfNull(screen);

        var resized = _width != screen.ImageWidth || _height != screen.ImageHeight || _buffer.Length == 0;
        if (resized)
        {
            _width = screen.ImageWidth;
            _height = screen.ImageHeight;
            _buffer = new byte[Stride * _height];
        }

        _geometryId = screen.GeometryId;
        _hasGeometry = true;
        _lastCompleteFrameId = -1;
        _currentFrameId = -1;
        _frameActive = false;
        _expectedTiles = 0;
        _receivedTiles = 0;

        if (resized)
        {
            // Буфер новый и пустой: до первого тайла показывать его нельзя — будет чёрный экран.
            HasContent = false;
            Version++;
        }

        return resized;
    }

    /// <summary>
    /// Начинает кадр. Возвращает <c>false</c>, если кадр применять нельзя: геометрия не описана,
    /// кадр чужого поколения или он старее уже собранного.
    /// </summary>
    public bool ApplyBegin(VideoFrameBeginCommand begin)
    {
        ArgumentNullException.ThrowIfNull(begin);

        if (!_hasGeometry || begin.GeometryId != _geometryId)
        {
            TilesDropped += begin.TileCount;
            return false;
        }

        if (begin.FrameId <= _lastCompleteFrameId)
        {
            TilesDropped += begin.TileCount;
            return false;
        }

        _currentFrameId = begin.FrameId;
        _expectedTiles = begin.TileCount;
        _receivedTiles = 0;
        _frameActive = begin.TileCount > 0;

        // Опорный кадр буфер НЕ обнуляет: он и так покрывает весь экран, а обнуление
        // показывало чёрный кадр — клиент успевал нарисовать пустой буфер до прихода тайлов.
        // Видно это тем сильнее, чем медленнее канал; на петле окно длиной в миллисекунду,
        // по сети — заметное мигание.

        if (!_frameActive)
        {
            // Кадр без тайлов — «только курсор»; считать его собранным сразу.
            _lastCompleteFrameId = _currentFrameId;
        }

        return true;
    }

    /// <summary>
    /// Применяет тайл: декодирует JPEG и накладывает на буфер. Возвращает <c>false</c>, если
    /// тайл отброшен (чужая геометрия, не тот кадр, ошибка декодирования).
    /// </summary>
    public bool ApplyTile(VideoFrameTileCommand tile)
    {
        ArgumentNullException.ThrowIfNull(tile);

        if (!_hasGeometry || tile.GeometryId != _geometryId || tile.FrameId != _currentFrameId)
        {
            TilesDropped++;
            return false;
        }

        var rect = Rectangle.Intersect(new Rectangle(0, 0, _width, _height),
            new Rectangle(tile.X, tile.Y, tile.Width, tile.Height));
        if (rect.Width <= 0 || rect.Height <= 0 || tile.ImageData.IsEmpty)
        {
            TilesDropped++;
            return false;
        }

        if (!Blit(tile.ImageData.Span, rect))
        {
            TilesDropped++;
            return false;
        }

        HasContent = true;
        TilesApplied++;
        Version++;
        _receivedTiles++;

        if (_frameActive && _receivedTiles >= _expectedTiles)
        {
            _lastCompleteFrameId = _currentFrameId;
            _frameActive = false;
        }

        return true;
    }

    /// <summary>Сбрасывает состояние кадров, сохраняя буфер (например, при переподключении потока).</summary>
    public void ResetFrames()
    {
        _lastCompleteFrameId = -1;
        _currentFrameId = -1;
        _frameActive = false;
        _expectedTiles = 0;
        _receivedTiles = 0;
    }

    private bool Blit(ReadOnlySpan<byte> jpeg, Rectangle rect)
    {
        try
        {
            using var stream = new MemoryStream(jpeg.ToArray(), writable: false);
            using var bitmap = new Bitmap(stream);
            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppRgb);
            try
            {
                var copyWidth = Math.Min(rect.Width, bitmap.Width);
                var copyHeight = Math.Min(rect.Height, bitmap.Height);
                var stride = Stride;
                for (var row = 0; row < copyHeight; row++)
                {
                    var sourceRow = data.Scan0 + (row * data.Stride);
                    var destinationOffset = ((rect.Y + row) * stride) + (rect.X * 4);
                    Marshal.Copy(sourceRow, _buffer, destinationOffset, copyWidth * 4);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"Тайл {rect} не декодирован: {ex.Message}", nameof(VideoFrameReceiver));
            return false;
        }
    }

    public void Dispose() => _buffer = [];
}
