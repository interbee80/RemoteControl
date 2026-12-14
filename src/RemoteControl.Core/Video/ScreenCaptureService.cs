using System.Drawing;
using System.Drawing.Imaging;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Util;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Video;

/// <summary>Контекст одного снятого кадра, передаваемый потребителям.</summary>
public sealed class FrameContext
{
    public required FrameBuffer Native { get; init; }
    public required ScreenInfoDto Info { get; init; }
    public required IReadOnlyList<Rectangle> DirtyRects { get; init; }
    public required bool GeometryChanged { get; init; }
    public required int FrameId { get; init; }
    public required long TimestampMs { get; init; }

    /// <summary>Прямоугольник на экране, соответствующий <see cref="Native"/>.</summary>
    public Rectangle SourceRect => new(Info.OriginX, Info.OriginY, Native.Width, Native.Height);
}

/// <summary>
/// Потребитель видеопотока. Вызывается из потока захвата, поэтому реализация
/// обязана работать быстро и не блокироваться на сети (отправка — через очередь).
/// </summary>
public interface IVideoConsumer
{
    string ConsumerId { get; }
    QualityProfileDto Quality { get; }

    /// <summary>Один раз при подключении и при изменении конфигурации экранов.</summary>
    void OnScreenInfo(ScreenInfoDto info);

    /// <summary>Кодирование и постановка кадра в очередь отправки.</summary>
    void OnFrame(FrameContext context, bool forceKeyFrame);
}

/// <summary>
/// Кодировщик кадров для одного потребителя: держит собственный масштабированный буфер,
/// «предыдущий» кадр для детекции изменений и буфер пакета.
/// </summary>
public sealed class VideoFrameProducer : IDisposable
{
    private readonly PooledBufferWriter _writer = new(512 * 1024);
    private readonly List<EncodedTile> _tiles = new(64);
    private readonly List<Rectangle> _rects = new(64);

    private FrameBuffer? _current;
    private FrameBuffer? _previous;
    private Rectangle _lastCaptureRect;
    private DateTime _lastKeyFrameUtc = DateTime.MinValue;
    private int _frameId;

    public VideoFrameProducer(QualityProfileDto quality) => Quality = quality.Clone();

    public QualityProfileDto Quality { get; set; }

    /// <summary>Статистика: сколько байт отправлено и сколько было «пустых» кадров.</summary>
    public long BytesEncoded { get; private set; }
    public long FramesEncoded { get; private set; }
    public long FramesSkipped { get; private set; }

    /// <summary>
    /// Возвращает готовый пакет VideoFrame или null, если изменения незначимы.
    /// </summary>
    public ReadOnlyMemory<byte>? Produce(FrameContext context, bool forceKeyFrame)
    {
        var quality = Quality;
        var captureRect = context.SourceRect;
        var scaledWidth = Math.Max(1, (int)Math.Round(context.Native.Width * quality.Scale));
        var scaledHeight = Math.Max(1, (int)Math.Round(context.Native.Height * quality.Scale));

        var buffer = EnsureBuffers(scaledWidth, scaledHeight, out var geometryChanged);
        var previous = _previous!;

        var scale = (double)scaledWidth / context.Native.Width;
        CopyInto(buffer, context.Native, scaledWidth, scaledHeight, Math.Abs(scale - 1.0) < 0.001);

        if (Quality.ColorBits == 16)
        {
            ScreenGrabber.PosterizeTo16Bit(buffer);
        }

        var keyFrame = forceKeyFrame || geometryChanged ||
                       _lastCaptureRect != captureRect ||
                       (quality.FullFrameIntervalMs > 0 &&
                        (DateTime.UtcNow - _lastKeyFrameUtc).TotalMilliseconds >= quality.FullFrameIntervalMs);

        _rects.Clear();
        if (keyFrame)
        {
            _rects.Add(new Rectangle(0, 0, scaledWidth, scaledHeight));
        }
        else if (quality.OnlyChangedRegions)
        {
            TileDiffer.ComputeDirtyRects(previous, buffer, quality.TileSize, 48, _rects);
        }
        else
        {
            _rects.Add(new Rectangle(0, 0, scaledWidth, scaledHeight));
        }

        if (_rects.Count == 0)
        {
            FramesSkipped++;
            return null;
        }

        var isFullFrame = _rects.Count == 1 && _rects[0].Width == scaledWidth && _rects[0].Height == scaledHeight;
        if (isFullFrame)
        {
            keyFrame = true;
        }

        if (keyFrame)
        {
            _lastKeyFrameUtc = DateTime.UtcNow;
        }

        _tiles.Clear();
        using (var bitmap = buffer.Wrap())
        {
            foreach (var rect in _rects)
            {
                var data = JpegEncoder.EncodeRegion(bitmap, rect, quality.JpegQuality);
                if (data.Length == 0)
                {
                    continue;
                }

                _tiles.Add(new EncodedTile(rect.X, rect.Y, rect.Width, rect.Height, data));
            }
        }

        if (_tiles.Count == 0)
        {
            FramesSkipped++;
            return null;
        }

        // Фиксируем изменения в «предыдущем» кадре только после успешного кодирования.
        TileDiffer.CommitRegions(previous, buffer, _rects);

        var flags = VideoFramePacket.VideoFlags.None;
        if (keyFrame)
        {
            flags |= VideoFramePacket.VideoFlags.KeyFrame;
        }

        if (geometryChanged || _lastCaptureRect != captureRect)
        {
            flags |= VideoFramePacket.VideoFlags.GeometryChanged;
        }

        if (quality.DrawCursor)
        {
            flags |= VideoFramePacket.VideoFlags.HasCursor;
        }

        _lastCaptureRect = captureRect;
        _frameId++;

        _writer.Reset();
        VideoFramePacket.Encode(_writer, _frameId, flags, captureRect.X, captureRect.Y, captureRect.Width,
            captureRect.Height, scaledWidth, scaledHeight, scale, _tiles);

        BytesEncoded += _writer.Length;
        FramesEncoded++;

        return _writer.WrittenMemory;
    }

    private FrameBuffer EnsureBuffers(int width, int height, out bool geometryChanged)
    {
        geometryChanged = false;
        if (_current is null || _current.Width != width || _current.Height != height)
        {
            _current?.Dispose();
            _previous?.Dispose();
            _current = new FrameBuffer(width, height);
            _previous = new FrameBuffer(width, height);
            _previous.Clear();
            geometryChanged = true;
        }

        return _current;
    }

    private static void CopyInto(FrameBuffer destination, FrameBuffer source, int width, int height, bool direct)
    {
        if (direct)
        {
            Win32.Gdi32.BitBlt(destination.MemoryDc, 0, 0, width, height, source.MemoryDc, 0, 0,
                Win32.Win32Types.SRCCOPY);
            return;
        }

        var previousMode = Win32.Gdi32.SetStretchBltMode(destination.MemoryDc, Win32.Win32Types.HALFTONE);
        Win32.Gdi32.SetBrushOrgEx(destination.MemoryDc, 0, 0, IntPtr.Zero);
        Win32.Gdi32.StretchBlt(destination.MemoryDc, 0, 0, width, height, source.MemoryDc, 0, 0,
            source.Width, source.Height, Win32.Win32Types.SRCCOPY);
        Win32.Gdi32.SetStretchBltMode(destination.MemoryDc, previousMode);
    }

    /// <summary>Сбросить состояние (например, при запросе опорного кадра).</summary>
    public void Reset()
    {
        _previous?.Clear();
        _lastKeyFrameUtc = DateTime.MinValue;
        _lastCaptureRect = Rectangle.Empty;
    }

    public void Dispose()
    {
        _current?.Dispose();
        _previous?.Dispose();
        _current = null;
        _previous = null;
        _writer.Dispose();
    }
}

/// <summary>
/// Общий конвейер захвата: один поток снимает экран и раздаёт кадры всем подключённым
/// потребителям, каждый из которых кодирует картинку под своё качество.
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    private const int MaxHistory = 64;

    private readonly List<ConsumerState> _consumers = new();
    private readonly List<(int Version, Rectangle[] Rects)> _history = new();
    private readonly ScreenGrabber _grabber = new();
    private readonly Func<ScreenInfoDto> _screenInfoProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private ScreenInfoDto _screenInfo;
    private Thread? _thread;
    private int _version;
    private int _frameId;
    private DateTime _lastScreenInfoRefresh = DateTime.MinValue;
    private volatile bool _captureAllMonitors = true;
    private volatile int _activeMonitor = -1;

    public ScreenCaptureService(Func<ScreenInfoDto>? screenInfoProvider = null)
    {
        _screenInfoProvider = screenInfoProvider ?? (() => ScreenInfoProvider.Query(_captureAllMonitors, _activeMonitor));
        _screenInfo = _screenInfoProvider();
    }

    public ScreenInfoDto ScreenInfo => _screenInfo;

    /// <summary>Признак успешного последнего захвата.</summary>
    public bool LastCaptureSucceeded { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Изменение конфигурации экранов или рабочего стола.</summary>
    public event Action<ScreenInfoDto>? ScreenInfoChanged;

    public double CurrentFps { get; private set; }

    public void SetMonitorSelection(bool allMonitors, int monitorIndex)
    {
        _captureAllMonitors = allMonitors;
        _activeMonitor = allMonitors ? -1 : monitorIndex;
        _lastScreenInfoRefresh = DateTime.MinValue;
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "RC-ScreenCapture",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public void Register(IVideoConsumer consumer)
    {
        lock (_gate)
        {
            _consumers.RemoveAll(c => c.Consumer.ConsumerId == consumer.ConsumerId);
            _consumers.Add(new ConsumerState(consumer, _version));
        }

        consumer.OnScreenInfo(_screenInfo);
    }

    public void Unregister(string consumerId)
    {
        lock (_gate)
        {
            _consumers.RemoveAll(c => c.Consumer.ConsumerId == consumerId);
        }
    }

    private void CaptureLoop()
    {
        var token = _cts.Token;
        var frameStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var lastFrameTime = 0L;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var maxFps = 1;
                lock (_gate)
                {
                    foreach (var state in _consumers)
                    {
                        maxFps = Math.Max(maxFps, Math.Clamp(state.Consumer.Quality.MaxFps, 1, 60));
                    }
                }

                var intervalMs = 1000.0 / maxFps;
                var elapsed = frameStopwatch.ElapsedMilliseconds - lastFrameTime;
                if (elapsed < intervalMs)
                {
                    var wait = (int)Math.Max(1, intervalMs - elapsed);
                    token.WaitHandle.WaitOne(wait);
                    continue;
                }

                lastFrameTime = frameStopwatch.ElapsedMilliseconds;

                RefreshScreenInfoIfNeeded();

                var captureRect = ScreenInfoProvider.CaptureRectangle(_screenInfo);
                var geometryChanged = _grabber.Native is null ||
                                      _grabber.Native.Width != captureRect.Width ||
                                      _grabber.Native.Height != captureRect.Height;

                if (!_grabber.Capture(captureRect, 1.0, _screenInfo.Monitors.Count > 0, out geometryChanged,
                        out var error))
                {
                    LastCaptureSucceeded = false;
                    LastError = error;
                    token.WaitHandle.WaitOne(200);
                    continue;
                }

                LastCaptureSucceeded = true;
                LastError = null;

                var native = _grabber.Native!;
                _frameId++;

                // Детекция изменений на натуральном кадре — единая для всех потребителей.
                var dirtyRects = ComputeSharedDirty(native, geometryChanged);

                var context = new FrameContext
                {
                    Native = native,
                    Info = _screenInfo,
                    DirtyRects = dirtyRects,
                    GeometryChanged = geometryChanged,
                    FrameId = _frameId,
                    TimestampMs = frameStopwatch.ElapsedMilliseconds,
                };

                Dispatch(context, dirtyRects, geometryChanged);

                CurrentFps = 1000.0 / Math.Max(1, intervalMs);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Diagnostics.Log.Warn($"Ошибка цикла захвата: {RcJsonDescribe(ex)}", nameof(ScreenCaptureService));
                token.WaitHandle.WaitOne(500);
            }
        }
    }

    private static string RcJsonDescribe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    private readonly List<Rectangle> _scratchRects = new();
    private FrameBuffer? _sharedPrevious;

    private List<Rectangle> ComputeSharedDirty(FrameBuffer native, bool geometryChanged)
    {
        try
        {
            if (_sharedPrevious is null || _sharedPrevious.Width != native.Width ||
                _sharedPrevious.Height != native.Height || geometryChanged)
            {
                _sharedPrevious?.Dispose();
                _sharedPrevious = new FrameBuffer(native.Width, native.Height);
                _sharedPrevious.Clear();
                _scratchRects.Clear();
                _scratchRects.Add(new Rectangle(0, 0, native.Width, native.Height));
                _sharedPrevious.CopyRegionFrom(native, _scratchRects[0]);
                return new List<Rectangle>(_scratchRects);
            }

            _scratchRects.Clear();
            TileDiffer.ComputeDirtyRects(_sharedPrevious, native, 32, 96, _scratchRects);
            if (_scratchRects.Count > 0)
            {
                TileDiffer.CommitRegions(_sharedPrevious, native, _scratchRects);
            }

            return new List<Rectangle>(_scratchRects);
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Debug($"Детекция изменений: {ex.Message}", nameof(ScreenCaptureService));
            return [new Rectangle(0, 0, native.Width, native.Height)];
        }
    }

    private void Dispatch(FrameContext context, List<Rectangle> dirtyRects, bool geometryChanged)
    {
        _version++;
        _history.Add((_version, dirtyRects.ToArray()));
        while (_history.Count > MaxHistory)
        {
            _history.RemoveAt(0);
        }

        List<ConsumerState> snapshot;
        lock (_gate)
        {
            snapshot = _consumers.ToList();
        }

        if (snapshot.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var oldestVersion = _history.Count > 0 ? _history[0].Version : _version;

        foreach (var state in snapshot)
        {
            try
            {
                var maxFps = Math.Clamp(state.Consumer.Quality.MaxFps, 1, 60);
                if (state.LastFrameUtc != DateTime.MinValue &&
                    (now - state.LastFrameUtc).TotalMilliseconds < 1000.0 / maxFps)
                {
                    continue;
                }

                state.LastFrameUtc = now;

                if (geometryChanged || _screenInfoChanged)
                {
                    state.Consumer.OnScreenInfo(_screenInfo);
                }

                var keyFrameRequested = state.ForceKeyFrame || state.LastVersion < oldestVersion;
                state.ForceKeyFrame = false;
                state.LastVersion = _version;
                state.Consumer.OnFrame(context, keyFrameRequested);
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Warn($"Потребитель {state.Consumer.ConsumerId}: {RcJsonDescribe(ex)}",
                    nameof(ScreenCaptureService));
            }
        }

        _screenInfoChanged = false;
    }

    private bool _screenInfoChanged;

    private void RefreshScreenInfoIfNeeded()
    {
        if ((DateTime.UtcNow - _lastScreenInfoRefresh).TotalSeconds < 2 &&
            _lastScreenInfoRefresh != DateTime.MinValue)
        {
            return;
        }

        _lastScreenInfoRefresh = DateTime.UtcNow;
        var info = _screenInfoProvider();
        if (ScreenInfoProvider.IsSameGeometry(info, _screenInfo))
        {
            _screenInfo = info;
            return;
        }

        _screenInfo = info;
        _screenInfoChanged = true;
        Diagnostics.Log.Info($"Конфигурация экранов изменилась: {info.VirtualWidth}x{info.VirtualHeight}, " +
                             $"рабочий стол «{info.DesktopName}»", nameof(ScreenCaptureService));
        try
        {
            ScreenInfoChanged?.Invoke(info);
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Debug($"Обработчик ScreenInfoChanged: {ex.Message}", nameof(ScreenCaptureService));
        }
    }

    public void RequestKeyFrame(string consumerId)
    {
        lock (_gate)
        {
            foreach (var state in _consumers.Where(c => c.Consumer.ConsumerId == consumerId))
            {
                state.ForceKeyFrame = true;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _thread?.Join(2000);
        }
        catch
        {
            // ignore
        }

        _grabber.Dispose();
        _sharedPrevious?.Dispose();
        _cts.Dispose();
    }

    private sealed class ConsumerState(IVideoConsumer consumer, int lastVersion)
    {
        public IVideoConsumer Consumer { get; } = consumer;
        public int LastVersion { get; set; } = lastVersion;
        public DateTime LastFrameUtc { get; set; } = DateTime.MinValue;
        public bool ForceKeyFrame { get; set; }
    }
}
