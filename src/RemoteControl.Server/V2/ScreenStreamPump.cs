using System.Diagnostics;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Interfaces;
using RemoteControl.Core.Video.V2;

namespace RemoteControl.Server.V2;

/// <summary>
/// Насос видеопотока: снимает экран с заданной частотой, кодирует изменившиеся области и
/// отправляет кадры в привязанное соединение видео.
/// </summary>
/// <remarks>
/// Частота кадров и качество приходят из настройки передачи (<c>ConfigSet</c>): насос читает
/// их перед каждым кадром, поэтому смена настроек действует сразу, без перезапуска потока.
/// Если изменений нет — кадр не кодируется и не отправляется вовсе: это главный источник
/// экономии в режиме просмотра.
/// </remarks>
public sealed class ScreenStreamPump : IDisposable
{
    private readonly IProtocol _protocol;
    private readonly ScreenVideoSource _source;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly CursorReporter _cursor = new();

    private VideoFrameEncoder _encoder;
    private int _frameRate;
    private double _nextFrameDueMs;

    /// <summary>Частота сообщений о курсоре (кадров в секунду), из настройки канала.</summary>
    private int _cursorRate = 10;

    /// <summary>Передавать ли курсор отдельными командами (иначе его не видно вовсе).</summary>
    private bool _cursorEnabled = true;

    private double _nextCursorDueMs;

    /// <summary>Когда в следующий раз писать пульс потока.</summary>
    private double _nextHealthDueMs;

    /// <summary>Последний отправленный вид курсора: повторно один и тот же не шлём.</summary>
    private CursorType? _lastCursorShape;

    /// <param name="protocol">Соединение данных, привязанное к потоку видео.</param>
    /// <param name="source">Источник кадров.</param>
    /// <param name="settings">Начальные настройки кодирования.</param>
    /// <param name="frameRate">Начальная частота кадров.</param>
    public ScreenStreamPump(IProtocol protocol, ScreenVideoSource source, VideoEncoderSettings? settings = null,
        int frameRate = 15)
    {
        _protocol = protocol ?? throw new ArgumentNullException(nameof(protocol));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _encoder = new VideoFrameEncoder(settings);
        _frameRate = Math.Clamp(frameRate, 1, 60);
    }

    /// <summary>Сколько кадров отправлено.</summary>
    public int FramesSent { get; private set; }

    /// <summary>Сколько байт отправлено.</summary>
    public long BytesSent { get; private set; }

    /// <summary>Сколько раз кадр не отправлялся, потому что изменений не было.</summary>
    public int FramesSkipped { get; private set; }

    /// <summary>Когда отправлен последний кадр (UTC) — по нему сторож сеанса видит, что поток жив.</summary>
    public DateTime? LastFrameSentUtc { get; private set; }

    /// <summary>Меняет частоту кадров и качество на ходу (после <c>ConfigSet</c>).</summary>
    public void ApplySettings(VideoEncoderSettings settings, int frameRate)
    {
        // Нумерацию кадров продолжаем: приёмник отбрасывает всё, что не новее собранного,
        // и после сброса счётчика картинка замирала до тех пор, пока он не догонит прежние номера.
        var nextFrameId = _encoder.LastFrameId;
        _encoder.Dispose();
        _encoder = new VideoFrameEncoder(settings, nextFrameId);
        _frameRate = Math.Clamp(frameRate, 1, 60);
        _nextFrameDueMs = 0;
    }

    /// <summary>Меняет частоту и включённость сообщений о курсоре (тоже на ходу).</summary>
    public void ApplyCursorSettings(bool enabled, int cursorRate)
    {
        _cursorEnabled = enabled;
        _cursorRate = Math.Clamp(cursorRate, 1, 60);
        _nextCursorDueMs = 0;
    }

    /// <summary>
    /// Отправляет вид курсора (если сменился) и его положение в долях области захвата.
    /// Вид меняется редко, положение — постоянно, поэтому вид уходит только по изменению.
    /// </summary>
    private async Task SendCursorAsync(CancellationToken cancellationToken)
    {
        var rect = _source.LastCaptureRect;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        if (!_cursor.TryRead(out var shape, out var visible, out var screenX, out var screenY))
        {
            return;
        }

        if (_lastCursorShape != shape)
        {
            _lastCursorShape = shape;
            await _protocol.Send(new VideoCursorShapeCommand(shape), cancellationToken).ConfigureAwait(false);
        }

        // Координаты нормализуем к области захвата: область может быть не одна и начинаться
        // с отрицательных значений (монитор слева от главного).
        var x = (ushort)Math.Clamp((screenX - rect.Left) * 65535.0 / rect.Width, 0, 65535);
        var y = (ushort)Math.Clamp((screenY - rect.Top) * 65535.0 / rect.Height, 0, 65535);
        await _protocol.Send(new VideoCursorUpdateCommand(x, y, visible), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Гоняет поток, пока соединение не закроется или не отменят.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Каждый кадр: снять экран, при смене геометрии — прислать описание экрана и опорный
        // кадр, иначе отправить только изменившиеся области.
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var interval = 1000.0 / _frameRate;
                var now = _clock.Elapsed.TotalMilliseconds;
                if (now < _nextFrameDueMs)
                {
                    await Task.Delay((int)Math.Min(interval, _nextFrameDueMs - now), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                _nextFrameDueMs = now + interval;

                var geometryChanged = _source.TryCapture(out var frame, out var captureError);
                if (!string.IsNullOrEmpty(captureError))
                {
                    Log.Warn($"Захват экрана: {captureError}", nameof(ScreenStreamPump));
                }

                if (frame is null)
                {
                    continue;
                }

                if (geometryChanged)
                {
                    await _protocol.Send(_source.DescribeScreen(), cancellationToken).ConfigureAwait(false);
                    _encoder.Reset();
                }

                // Курсор идёт своим ритмом: он нужен чаще описания экрана, но реже кадров —
                // иначе указатель дёргался бы вслед за JPEG-тайлами.
                // Пульс потока: раз в пять секунд одна строка о том, что происходит. По ней
                // видно, жив ли захват и уходят ли кадры, когда у клиента «замерла картинка».
                if (now >= _nextHealthDueMs)
                {
                    _nextHealthDueMs = now + 5000;
                    Log.Debug($"Пульс видео: кадров {FramesSent}, пропущено {FramesSkipped}, " +
                              $"отправлено {BytesSent / 1024} КБ, рабочий стол «{_source.LastDesktopName}», " +
                              $"сбоев захвата {_source.CaptureFailures}", nameof(ScreenStreamPump));
                }

                if (_cursorEnabled && now >= _nextCursorDueMs)
                {
                    _nextCursorDueMs = now + (1000.0 / _cursorRate);
                    await SendCursorAsync(cancellationToken).ConfigureAwait(false);
                }

                var encoded = _encoder.Encode(frame, _source.GeometryId, forceKeyFrame: geometryChanged);
                if (encoded is null)
                {
                    FramesSkipped++;
                    continue;
                }

                await VideoFrameSender.SendAsync(_protocol, encoded, cancellationToken).ConfigureAwait(false);
                FramesSent++;
                BytesSent += encoded.TotalBytes;
                LastFrameSentUtc = DateTime.UtcNow;
            }
        }
        catch (OperationCanceledException)
        {
            // штатное завершение
        }
        catch (Exception ex)
        {
            Log.Warn($"Видеопоток остановлен: {ex.GetType().Name}: {ex.Message}", nameof(ScreenStreamPump));
        }
        finally
        {
            Log.Info($"Видеопоток завершён: кадров {FramesSent}, пропусков {FramesSkipped}, " +
                     $"отправлено {BytesSent / 1024} КБ", nameof(ScreenStreamPump));
        }
    }

    public void Dispose() => _encoder.Dispose();
}
