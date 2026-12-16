using System.Drawing;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Video;
using RemoteControl.Core.Win32;
#pragma warning disable CS0618 // типы старого обмена помечены устаревшими намеренно: он ещё работает

namespace RemoteControl.Server.V2;

/// <summary>
/// Источник кадров для потока видео: реальный захват экрана, приведённый к геометрии v2.
/// </summary>
/// <remarks>
/// Захват переиспользует готовый `ScreenGrabber` того же ядра: GDI BitBlt, масштаб, курсор и
/// работа с защищённым рабочим столом уже отлажены. Здесь только перевод геометрии в
/// <see cref="VideoScreenInfoCommand"/> и отслеживание смены этой геометрии.
/// </remarks>
public sealed class ScreenVideoSource : IDisposable
{
    private readonly ScreenGrabber _grabber = new();

    // Захват идёт на отдельном потоке, постоянно привязанном к входному рабочему столу: после
    // выхода пользователя или UAC поток из пула остаётся на уничтоженном столе, и картинка
    // замирает.
    private readonly DesktopAttachedThread _captureThread;
    private readonly bool _captureAllMonitors;
    private readonly double _scale;
    private readonly bool _drawCursor;

    /// <summary>Разрешено ли показывать защищённый рабочий стол (UAC, экран входа).</summary>
    private readonly bool _allowSecureDesktop;

    private ushort _geometryId;
    private ScreenInfoDto? _lastInfo;
    private Rectangle _lastCapture;
    private string _lastDesktopName = DesktopAccess.DefaultDesktop;

    /// <summary>Рабочий стол, смену на который ещё подтверждаем следующим кадром.</summary>
    private string? _pendingDesktopName;
    private int _pendingDesktopFrames;

    /// <summary>Сколько кадров подряд снять не удалось — по нему запускается восстановление.</summary>
    private int _captureFailures;

    /// <param name="captureAllMonitors">Захватывать весь виртуальный стол (все мониторы).</param>
    /// <param name="scale">Масштаб изображения (1.0 — без масштабирования).</param>
    /// <param name="drawCursor">Рисовать ли курсор внутри картинки.</param>
    public ScreenVideoSource(bool captureAllMonitors = true, double scale = 1.0, bool drawCursor = false,
        bool allowSecureDesktop = true)
    {
        _captureAllMonitors = captureAllMonitors;
        _scale = Math.Clamp(scale, 0.25, 1.0);
        _drawCursor = drawCursor;
        _allowSecureDesktop = allowSecureDesktop;
        _captureThread = new DesktopAttachedThread("screen-capture", allowSecureDesktop);
    }

    /// <summary>Описание экрана для текущих настроек — до первого захвата.</summary>
    public VideoScreenInfoCommand DescribeScreen()
    {
        var info = ScreenInfoProvider.Query(_captureAllMonitors);
        var capture = ScreenInfoProvider.CaptureRectangle(info);
        var width = Math.Max(1, (int)Math.Round(capture.Width * _scale));
        var height = Math.Max(1, (int)Math.Round(capture.Height * _scale));

        return new VideoScreenInfoCommand(_geometryId, VideoScreenInfoCommand.AllMonitors,
            ToDesktopKind(info), capture.X, capture.Y, capture.Width, capture.Height,
            width, height, _scale, info.DesktopName);
    }

    /// <summary>
    /// Снимает кадр. Возвращает <c>true</c>, если геометрия изменилась — тогда вызывающий
    /// обязан отправить новое описание экрана и опорный кадр.
    /// </summary>
    public bool TryCapture(out FrameBuffer? frame, out string error)
    {
        frame = null;
        error = string.Empty;

        var info = ScreenInfoProvider.Query(_captureAllMonitors);
        var capture = ScreenInfoProvider.CaptureRectangle(info);
        LastCaptureRect = capture;
        var geometryChanged = _lastInfo is null || !ScreenInfoProvider.IsSameGeometry(_lastInfo, info) ||
                              _lastCapture != capture;

        if (geometryChanged)
        {
            _lastInfo = info;
            _lastCapture = capture;
            _geometryId++;
        }

        var (captured, desktopChanged, captureError) = _captureThread.Run(() =>
        {
            var ok = _grabber.Capture(capture, _scale, _drawCursor, out var changed, out var failure,
                _allowSecureDesktop, attachDesktop: false);
            return (ok, changed, failure);
        });
        error = captureError;

        // Смена рабочего стола (UAC, экран входа и обратно) — это другой экран: клиенту нужны
        // новое описание и опорный кадр, иначе он показывает старую картинку поверх новой.
        //
        // Но это не смена геометрии: имя входного стола может «мигать» (OpenInputDesktop то
        // открывается, то нет), а каждый новый GeometryId означает сброс кодировщика и полный
        // кадр. На 15 кадрах в секунду это лавина трафика, и картинка у клиента замирает.
        // Поэтому смену подтверждаем двумя кадрами подряд и номер геометрии не трогаем.
        var desktopName = _grabber.LastDesktopName;
        if (string.Equals(desktopName, _lastDesktopName, StringComparison.OrdinalIgnoreCase))
        {
            _pendingDesktopName = null;
            _pendingDesktopFrames = 0;
        }
        else if (string.Equals(desktopName, _pendingDesktopName, StringComparison.OrdinalIgnoreCase))
        {
            _pendingDesktopFrames++;
            if (_pendingDesktopFrames >= 2)
            {
                Log.Info($"Рабочий стол сменился на «{desktopName}» — отправляю опорный кадр",
                    nameof(ScreenVideoSource));
                _lastDesktopName = desktopName;
                _pendingDesktopName = null;
                _pendingDesktopFrames = 0;
                geometryChanged = true;
            }
        }
        else
        {
            _pendingDesktopName = desktopName;
            _pendingDesktopFrames = 1;
        }

        if (desktopChanged)
        {
            // Размер кадра изменился — опорный кадр нужен независимо от смены стола.
            geometryChanged = true;
        }

        if (!captured)
        {
            // Сбой захвата на защищённом столе — обычно потеря привязки к рабочему столу.
            // Восстанавливаемся сами: переоткрываем входной стол со всеми правами. Без этого
            // картинка у клиента просто замирает, и в журнале нет ни одной причины.
            _captureFailures++;
            if (_captureFailures == 3)
            {
                Log.Warn($"Захват не удаётся ({error}) — переоткрываю входной рабочий стол",
                    nameof(ScreenVideoSource));
                if (_captureThread.TryReattachWithFullAccess(out var attachError))
                {
                    _captureFailures = 0;
                }
                else
                {
                    Log.Warn($"Переоткрыть рабочий стол не удалось: {attachError}",
                        nameof(ScreenVideoSource));
                }
            }

            return geometryChanged;
        }

        _captureFailures = 0;

        frame = _grabber.Scaled ?? _grabber.Native;
        return geometryChanged;
    }

    /// <summary>Сколько кадров подряд не удалось снять — для журнала и самовосстановления.</summary>
    public int CaptureFailures => _captureFailures;

    /// <summary>Имя рабочего стола, с которого снят последний кадр.</summary>
    public string LastDesktopName => _grabber.LastDesktopName;

    /// <summary>Номер поколения геометрии, к которому относится последний кадр.</summary>
    public ushort GeometryId => _geometryId;

    /// <summary>
    /// Область рабочего стола, которая попадает в кадр (в координатах экрана). Нужна, чтобы
    /// перевести положение курсора в доли 0…65535 — так же, как это делается для ввода.
    /// </summary>
    public Rectangle LastCaptureRect { get; private set; }

    private static DesktopKind ToDesktopKind(ScreenInfoDto info)
    {
        if (!info.IsSecureDesktop)
        {
            return DesktopKind.Default;
        }

        return string.Equals(info.DesktopName, "Winlogon", StringComparison.OrdinalIgnoreCase)
            ? DesktopKind.LogonScreen
            : DesktopKind.SecureUac;
    }

    public void Dispose()
    {
        _captureThread.Dispose();
        _grabber.Dispose();
    }
}
