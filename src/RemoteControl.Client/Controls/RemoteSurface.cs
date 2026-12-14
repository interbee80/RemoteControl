using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Video;
using RemoteControl.Core.Win32;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Client.Controls;

/// <summary>
/// Область просмотра удалённого экрана: рисует полученные кадры и превращает
/// движения мыши в нормализованные события ввода (0..65535 относительно кадра).
/// Клавиатуру обрабатывает либо сама панель (WPF), либо низкоуровневый хук — см. RemoteSessionView.
/// </summary>
public sealed class RemoteSurface : FrameworkElement
{
    private WriteableBitmap? _bitmap;
    private int _imageWidth;
    private int _imageHeight;
    private Rect _contentRect = Rect.Empty;

    /// <summary>Время последнего сообщения о потерянном вводе (для троттлинга журнала).</summary>
    private long _lastMappingReportMs;
    private bool _mouseCaptured;
    private Point _lastPosition = new(-1, -1);

    public RemoteSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        FocusVisualStyle = null;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
    }

    /// <summary>Готовое событие ввода (координаты уже нормализованы).</summary>
    public event Action<InputRecord>? InputEvent;

    /// <summary>
    /// Фон вокруг изображения, когда пропорции кадра не совпадают с окном.
    /// Цвет приходит из темы (Theme.xaml) через XAML панели сеанса.
    /// </summary>
    public Brush LetterboxBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x14));

    /// <summary>Цвет подсказки «нет изображения».</summary>
    public Brush HintBrush { get; set; } = Brushes.Gray;

    /// <summary>Признак «растягивать по размеру окна» (иначе — 1:1 с прокруткой).</summary>
    public bool StretchToFit { get; set; } = true;

    /// <summary>Обрабатывать клавиатуру через события WPF (когда хук недоступен).</summary>
    public bool HandleKeyboardLocally { get; set; }

    public int ImageWidth => _imageWidth;
    public int ImageHeight => _imageHeight;

    public bool HasFrame => _bitmap is not null;

    /// <summary>Обновление изображения из собранного кадра. Вызывать только в потоке UI.</summary>
    public void UpdateFrame(VideoAssembler assembler, bool forceReset = false)
    {
        var width = assembler.Width;
        var height = assembler.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (_bitmap is null || _imageWidth != width || _imageHeight != height || forceReset)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _bitmap = new WriteableBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Bgra32, null);
            _imageWidth = width;
            _imageHeight = height;
            InvalidateMeasure();
        }

        var bytesPerPixel = 4;
        _bitmap.Lock();
        try
        {
            // Копирование напрямую из буфера сборщика — без промежуточных массивов.
            _bitmap.WritePixels(new Int32Rect(0, 0, width, height), assembler.RawBuffer, assembler.Stride, 0);
        }
        finally
        {
            _bitmap.Unlock();
        }

        InvalidateVisual();
        _ = bytesPerPixel;
    }

    public void Clear()
    {
        _bitmap = null;
        _imageWidth = 0;
        _imageHeight = 0;
        _contentRect = Rect.Empty;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_imageWidth <= 0 || _imageHeight <= 0)
        {
            return new Size(0, 0);
        }

        if (StretchToFit)
        {
            return new Size(
                double.IsInfinity(availableSize.Width) ? _imageWidth : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? _imageHeight : availableSize.Height);
        }

        return new Size(_imageWidth, _imageHeight);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(LetterboxBrush, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        if (_bitmap is null)
        {
            _contentRect = Rect.Empty;
            var text = new FormattedText("Нет изображения — подключитесь к сеансу",
                System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 14, HintBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawingContext.DrawText(text,
                new Point((ActualWidth - text.Width) / 2, (ActualHeight - text.Height) / 2));
            return;
        }

        _contentRect = ComputeContentRect();
        drawingContext.DrawImage(_bitmap, _contentRect);
    }

    private Rect ComputeContentRect()
    {
        if (_bitmap is null)
        {
            return Rect.Empty;
        }

        if (!StretchToFit)
        {
            return new Rect(0, 0, _imageWidth, _imageHeight);
        }

        var scale = Math.Min(ActualWidth / _imageWidth, ActualHeight / _imageHeight);
        if (scale <= 0 || double.IsInfinity(scale))
        {
            scale = 1;
        }

        var width = _imageWidth * scale;
        var height = _imageHeight * scale;
        return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    private (ushort X, ushort Y)? MapPoint(Point point)
    {
        if (_contentRect.IsEmpty || _contentRect.Width <= 0 || _contentRect.Height <= 0)
        {
            // Диагностика: пока кадра нет, координаты не с чем сопоставить, и ввод
            // молча пропадает — именно это выглядит как «мышь не работает».
            ReportMappingProblem("кадр ещё не получен");
            return null;
        }

        var x = (point.X - _contentRect.X) / _contentRect.Width;
        var y = (point.Y - _contentRect.Y) / _contentRect.Height;
        if (StretchToFit)
        {
            x = Math.Clamp(x, 0, 1);
            y = Math.Clamp(y, 0, 1);
        }
        else if (x < 0 || x > 1 || y < 0 || y > 1)
        {
            ReportMappingProblem("точка вне изображения");
            return null;
        }

        return ((ushort)Math.Round(x * 65535), (ushort)Math.Round(y * 65535));
    }

    /// <summary>Сообщить о потере ввода — не чаще раза в секунду, чтобы не забивать журнал.</summary>
    private void ReportMappingProblem(string reason)
    {
        var now = Environment.TickCount64;
        if (now - _lastMappingReportMs < 1000)
        {
            return;
        }

        _lastMappingReportMs = now;
        Log.Debug($"Ввод не отправлен: {reason}.", nameof(RemoteSurface));
    }

    // ---------------------------------------------------------------- мышь

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var mapped = MapPoint(e.GetPosition(this));
        if (mapped is null)
        {
            return;
        }

        // Троттлинг: не чаще ~120 событий/с и только при заметном смещении.
        if (Math.Abs(e.GetPosition(this).X - _lastPosition.X) < 1 &&
            Math.Abs(e.GetPosition(this).Y - _lastPosition.Y) < 1)
        {
            return;
        }

        _lastPosition = e.GetPosition(this);
        InputEvent?.Invoke(InputRecord.MouseMove(mapped.Value.X, mapped.Value.Y, Environment.TickCount));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        CaptureMouse();
        _mouseCaptured = true;
        SendButton(0, down: true);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        SendButton(0, down: false);
        if (_mouseCaptured)
        {
            ReleaseMouseCapture();
            _mouseCaptured = false;
        }

        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        SendButton(1, down: true);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        SendButton(1, down: false);
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            SendButton(2, down: true);
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            SendButton(2, down: false);
        }
    }

    private void SendButton(int button, bool down)
    {
        var mapped = MapPoint(Mouse.GetPosition(this));
        if (mapped is null)
        {
            return;
        }

        InputEvent?.Invoke(InputRecord.MouseButton(button, down, mapped.Value.X, mapped.Value.Y,
            Environment.TickCount));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var mapped = MapPoint(e.GetPosition(this));
        if (mapped is null)
        {
            return;
        }

        // Один «щелчок» колеса = WHEEL_DELTA (120).
        var delta = (short)(e.Delta > 0 ? 120 : -120);
        var steps = Math.Max(1, Math.Abs(e.Delta) / 120);
        for (var i = 0; i < steps; i++)
        {
            InputEvent?.Invoke(InputRecord.MouseWheel(delta, horizontal: false, mapped.Value.X, mapped.Value.Y,
                Environment.TickCount));
        }

        e.Handled = true;
    }

    // ---------------------------------------------------------------- клавиатура (без хука)

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!HandleKeyboardLocally)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
        {
            return;
        }

        InputEvent?.Invoke(KeyMap.CreateKey(virtualKey, down: true, e.Key == Key.System, Environment.TickCount));
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!HandleKeyboardLocally)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
        {
            return;
        }

        InputEvent?.Invoke(KeyMap.CreateKey(virtualKey, down: false, e.Key == Key.System, Environment.TickCount));
        e.Handled = true;
    }

    /// <summary>Отправить клавишу из кода (используется хуком и панелью инструментов).</summary>
    public void SendKey(int virtualKey, bool down, bool systemKey = false)
        => InputEvent?.Invoke(KeyMap.CreateKey(virtualKey, down, systemKey, Environment.TickCount));
}
