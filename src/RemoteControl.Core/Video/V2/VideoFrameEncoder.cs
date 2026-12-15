using System.Drawing;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Video.V2;

/// <summary>
/// Серверный сборщик кадров для протокола v2: держит предыдущий кадр, считает изменившиеся
/// области, кодирует их в JPEG и отдаёт готовые команды (<see cref="VideoFrameBeginCommand"/>
/// плюс <see cref="VideoFrameTileCommand"/>).
/// </summary>
/// <remarks>
/// Деление на прямоугольники и кодирование переиспользуют тот же код, что и v1
/// (<see cref="TileDiffer"/>, <see cref="JpegEncoder"/>): меняется не картинка, а упаковка —
/// вместо одного «толстого» пакета получаются команды, которые можно досылать по частям и
/// бросить на середине, если появился более свежий кадр.
/// <para>
/// Кодировщик не работает с сетью и не знает о соединениях: он отдаёт <see cref="EncodedFrame"/>,
/// а отправляет его <see cref="VideoFrameSender"/>.
/// </para>
/// </remarks>
public sealed class VideoFrameEncoder : IDisposable
{
    private readonly VideoEncoderSettings _settings;
    private readonly List<Rectangle> _rects = new(64);

    private FrameBuffer? _previous;
    private int _width;
    private int _height;
    private int _frameId;
    private DateTime _lastKeyFrameUtc = DateTime.MinValue;

    /// <param name="settings">Настройки кодирования.</param>
    /// <param name="startFrameId">
    /// С какого номера продолжать нумерацию. Нужен при смене настроек на ходу: приёмник
    /// отбрасывает кадры, которые не новее уже собранного, поэтому новый кодировщик обязан
    /// продолжить счёт, а не начинать с нуля — иначе картинка замирает, пока он не догонит.
    /// </param>
    public VideoFrameEncoder(VideoEncoderSettings? settings = null, int startFrameId = 0)
    {
        _settings = settings ?? VideoEncoderSettings.Default;
        _frameId = Math.Max(0, startFrameId);
    }

    /// <summary>Действующие настройки кодирования.</summary>
    public VideoEncoderSettings Settings => _settings;

    /// <summary>Сколько кадров закодировано.</summary>
    public int FramesEncoded { get; private set; }

    /// <summary>Сколько раз изменения оказались незначимыми и кадр не отправлялся.</summary>
    public int FramesSkipped { get; private set; }

    /// <summary>Сколько байт JPEG закодировано.</summary>
    public long BytesEncoded { get; private set; }

    /// <summary>Номер последнего закодированного кадра.</summary>
    public int LastFrameId => _frameId;

    /// <summary>
    /// Кодирует кадр. Возвращает <c>null</c>, если изменений нет — отправлять нечего.
    /// </summary>
    /// <param name="current">Текущий кадр; при смене размера кадр считается новым.</param>
    /// <param name="geometryId">Поколение геометрии, к которому относится кадр.</param>
    /// <param name="forceKeyFrame">Отправить опорный кадр независимо от изменений.</param>
    public EncodedFrame? Encode(FrameBuffer current, ushort geometryId, bool forceKeyFrame = false)
    {
        ArgumentNullException.ThrowIfNull(current);

        var width = current.Width;
        var height = current.Height;
        var geometryChanged = _previous is null || _width != width || _height != height;

        if (geometryChanged)
        {
            _previous?.Dispose();
            _previous = new FrameBuffer(width, height);
            _width = width;
            _height = height;
        }

        if (_settings.ColorBits == 16)
        {
            ScreenGrabber.PosterizeTo16Bit(current);
        }

        var keyFrame = forceKeyFrame || geometryChanged ||
                       (_settings.KeyFrameIntervalMs > 0 &&
                        (DateTime.UtcNow - _lastKeyFrameUtc).TotalMilliseconds >= _settings.KeyFrameIntervalMs);

        _rects.Clear();
        if (keyFrame)
        {
            _rects.Add(new Rectangle(0, 0, width, height));
        }
        else if (_settings.OnlyChangedRegions)
        {
            TileDiffer.ComputeDirtyRects(_previous, current, _settings.TileSize, _settings.MaxChangedRects, _rects);
        }
        else
        {
            _rects.Add(new Rectangle(0, 0, width, height));
        }

        if (_rects.Count == 0)
        {
            FramesSkipped++;
            return null;
        }

        // Кадр, закрывающий всё изображение, — всегда опорный, даже если пришёл как «изменение».
        if (_rects.Count == 1 && _rects[0].Width == width && _rects[0].Height == height)
        {
            keyFrame = true;
        }

        if (keyFrame)
        {
            _lastKeyFrameUtc = DateTime.UtcNow;
        }

        var frameId = _frameId + 1;
        var tiles = new List<VideoFrameTileCommand>(_rects.Count);
        var totalBytes = 0;

        using (var bitmap = current.Wrap())
        {
            foreach (var rect in _rects)
            {
                var jpeg = JpegEncoder.EncodeRegion(bitmap, rect, _settings.JpegQuality);
                if (jpeg.Length == 0)
                {
                    continue;
                }

                totalBytes += jpeg.Length;
                tiles.Add(new VideoFrameTileCommand(frameId, VideoTileFormat.Jpeg, geometryId,
                    rect.X, rect.Y, rect.Width, rect.Height, jpeg));
            }
        }

        if (tiles.Count == 0)
        {
            FramesSkipped++;
            return null;
        }

        // «Предыдущий» кадр обновляем только после успешного кодирования: иначе потерянная
        // область больше никогда не попадёт в кадр изменений.
        TileDiffer.CommitRegions(_previous!, current, _rects);
        _frameId = frameId;

        var flags = VideoFrameFlags.None;
        if (keyFrame)
        {
            flags |= VideoFrameFlags.KeyFrame;
        }

        if (geometryChanged)
        {
            flags |= VideoFrameFlags.GeometryChanged;
        }

        var begin = new VideoFrameBeginCommand(frameId, flags, geometryId, tiles.Count, totalBytes);
        FramesEncoded++;
        BytesEncoded += totalBytes;
        return new EncodedFrame(begin, tiles);
    }

    /// <summary>Забывает предыдущий кадр: следующий кадр будет опорным.</summary>
    public void Reset()
    {
        _previous?.Dispose();
        _previous = null;
        _width = 0;
        _height = 0;
        _lastKeyFrameUtc = DateTime.MinValue;
    }

    public void Dispose()
    {
        _previous?.Dispose();
        _previous = null;
    }
}
