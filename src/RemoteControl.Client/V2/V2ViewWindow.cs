using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;

namespace RemoteControl.Client.V2;

/// <summary>
/// Окно просмотра экрана по протоколу v2: подключается, входит по паролю и показывает
/// картинку без управления.
/// </summary>
/// <remarks>
/// Запуск: <c>RemoteControl.Client.exe --v2-view «адрес» «порт» «пароль»</c>. Окно сделано
/// кодом, без XAML: это диагностический режим просмотра, а не часть основного интерфейса.
/// Перерисовка идёт по таймеру и только когда у приёмника сменилась версия кадра — лишних
/// копий буфера в секунду не делается.
/// </remarks>
public sealed class V2ViewWindow : Window
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new()
    {
        Margin = new Thickness(8, 4, 8, 4),
        TextWrapping = TextWrapping.Wrap,
    };

    private readonly DispatcherTimer _timer;
    private readonly string _host;
    private readonly int _port;
    private readonly string _password;

    private V2ViewSession? _session;
    private WriteableBitmap? _bitmap;
    private long _shownVersion = -1;
    private int _framesShown;

    private V2ViewWindow(string host, int port, string password)
    {
        _host = host;
        _port = port;
        _password = password;

        Title = $"RemoteControl v2 — просмотр {host}:{port}";
        Width = 1280;
        Height = 800;
        Background = new SolidColorBrush(Color.FromRgb(24, 24, 24));
        var top = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
            Child = _status,
        };
        DockPanel.SetDock(top, Dock.Top);

        var panel = new DockPanel();
        panel.Children.Add(top);
        panel.Children.Add(_image);
        Content = panel;

        _status.Foreground = Brushes.Gainsboro;
        _status.Text = "Подключение…";

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => Render();
        _timer.Start();

        Loaded += async (_, _) => await ConnectAsync();
        Closed += async (_, _) => await ShutdownAsync();
    }

    /// <summary>Проверяет аргументы командной строки режима просмотра.</summary>
    public static bool TryParse(string[] args, out string host, out int port, out string password)
    {
        host = string.Empty;
        port = 0;
        password = string.Empty;

        var index = Array.FindIndex(args, argument =>
            string.Equals(argument, "--v2-view", StringComparison.OrdinalIgnoreCase));
        if (index < 0 || args.Length <= index + 2)
        {
            return false;
        }

        host = args[index + 1];
        if (!int.TryParse(args[index + 2], out port) || port is <= 0 or > 65535)
        {
            return false;
        }

        password = args.Length > index + 3 ? args[index + 3] : string.Empty;
        return true;
    }

    /// <summary>Создаёт и показывает окно просмотра.</summary>
    public static V2ViewWindow Create(string host, int port, string password)
        => new(host, port, password);

    private async Task ConnectAsync()
    {
        try
        {
            _status.Text = $"Вход на {_host}:{_port}…";
            var (session, error) = await V2ViewSession.ConnectAsync(_host, _port, _password,
                CancellationToken.None);

            if (session is null)
            {
                _status.Text = $"Не удалось подключиться: {error}";
                Log.Warn($"Режим просмотра v2: {error}", nameof(V2ViewWindow));
                return;
            }

            _session = session;
            session.ScreenChanged += OnScreenChanged;
            session.Closed += reason => Dispatcher.BeginInvoke(() =>
            {
                _status.Text = $"Сеанс завершён: {reason}";
            });

            _status.Text = "Ожидание кадров…";
            Log.Info($"Режим просмотра v2: подключено к {_host}:{_port}", nameof(V2ViewWindow));
        }
        catch (Exception ex)
        {
            _status.Text = $"Ошибка подключения: {ex.Message}";
            Log.Warn($"Режим просмотра v2: {ex.Message}", nameof(V2ViewWindow));
        }
    }

    private void OnScreenChanged(VideoScreenInfoCommand screen)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _bitmap = new WriteableBitmap(screen.ImageWidth, screen.ImageHeight, 96, 96, PixelFormats.Bgra32, null);
            _image.Source = _bitmap;
            _shownVersion = -1;
            _status.Text = $"Экран {screen.SourceWidth}×{screen.SourceHeight} → " +
                           $"{screen.ImageWidth}×{screen.ImageHeight}, «{screen.DesktopName}»";
        });
    }

    private void Render()
    {
        // Сбой отрисовки одного кадра не должен закрывать окно просмотра.
        try
        {
            RenderCore();
        }
        catch (Exception ex)
        {
            _timer.Stop();
            _status.Text = $"Отрисовка остановлена: {ex.GetType().Name}: {ex.Message}";
            Log.Warn($"Режим просмотра v2: отрисовка: {ex.Message}", nameof(V2ViewWindow));
        }
    }

    private void RenderCore()
    {
        var session = _session;
        var bitmap = _bitmap;
        if (session is null || bitmap is null)
        {
            return;
        }

        var receiver = session.Receiver;
        if (receiver.Version == _shownVersion || receiver.Width == 0 || receiver.Height == 0)
        {
            return;
        }

        var buffer = receiver.RawBuffer;
        if (buffer.Length < receiver.Stride * receiver.Height)
        {
            return;
        }

        // Размер буфера мог смениться между кадрами — сверяем перед копированием.
        if (bitmap.PixelWidth != receiver.Width || bitmap.PixelHeight != receiver.Height)
        {
            _shownVersion = -1;
            return;
        }

        bitmap.WritePixels(new Int32Rect(0, 0, receiver.Width, receiver.Height), buffer, receiver.Stride, 0);
        _shownVersion = receiver.Version;
        _framesShown++;

        if (_framesShown % 30 == 0)
        {
            _status.Text = $"Кадров показано: {_framesShown}, применено тайлов: {receiver.TilesApplied}, " +
                           $"отброшено: {receiver.TilesDropped}";
        }
    }

    private async Task ShutdownAsync()
    {
        _timer.Stop();
        if (_session is not null)
        {
            await _session.DisposeAsync();
            _session = null;
        }
    }
}
