using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;

namespace RemoteControl.Client.V2;

/// <summary>
/// Окно клиента на протоколе v2: подключение по адресу и паролю, вход, привязка потока видео
/// и показ экрана удалённой машины. Управления в этой версии нет.
/// </summary>
/// <remarks>
/// Это клиент по умолчанию; прежний интерфейс на старом протоколе запускается флагом
/// <c>--classic</c>. Адрес и пароль можно задать аргументами
/// (<c>--v2-view «адрес» «порт» «пароль»</c>) или ввести в строке подключения — без этого
/// режим было бы не с чего начать.
/// <para>
/// Окно сделано кодом, без XAML: это самостоятельный экран, а не часть прежнего интерфейса.
/// Перерисовка идёт по таймеру и только когда у приёмника сменилась версия кадра — лишних
/// копий буфера в секунду не делается.
/// </para>
/// </remarks>
public sealed class V2ViewWindow : Window
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new()
    {
        Margin = new Thickness(8, 4, 8, 4),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly TextBox _hostBox = new() { Width = 180, Text = "127.0.0.1", Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBox _portBox = new() { Width = 64, Text = "7451", Margin = new Thickness(0, 0, 6, 0) };
    private readonly PasswordBox _passwordBox = new() { Width = 140, Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _connectButton = new() { Content = "Подключиться", Padding = new Thickness(10, 2, 10, 2) };

    private readonly DispatcherTimer _timer;

    private V2ViewSession? _session;
    private WriteableBitmap? _bitmap;
    private long _shownVersion = -1;
    private int _framesShown;
    private bool _connecting;

    private V2ViewWindow(string host, int port, string password)
    {
        Title = "RemoteControl v2 — просмотр экрана";
        Services.WindowChrome.UseDarkTitleBar(this);
        Width = 1280;
        Height = 800;
        Background = new SolidColorBrush(Color.FromRgb(24, 24, 24));

        if (!string.IsNullOrWhiteSpace(host))
        {
            _hostBox.Text = host;
        }

        if (port is > 0 and < 65536)
        {
            _portBox.Text = port.ToString();
        }

        _passwordBox.Password = password;

        _status.Foreground = Brushes.Gainsboro;
        _status.Text = "Укажите адрес сервера и пароль, затем «Подключиться». " +
                           "Сервер нового протокола запускается так: RemoteControl.Server.exe --v2-screen --port 7451 --password «пароль».";
        _connectButton.Click += async (_, _) => await ConnectAsync();

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6, 8, 6) };
        bar.Children.Add(new TextBlock
        {
            Text = "Сервер:",
            Foreground = Brushes.Gainsboro,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        bar.Children.Add(_hostBox);
        bar.Children.Add(new TextBlock
        {
            Text = "Порт:",
            Foreground = Brushes.Gainsboro,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        bar.Children.Add(_portBox);
        bar.Children.Add(new TextBlock
        {
            Text = "Пароль:",
            Foreground = Brushes.Gainsboro,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        bar.Children.Add(_passwordBox);
        bar.Children.Add(_connectButton);

        var top = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
            Child = new StackPanel { Children = { bar, _status } },
        };
        DockPanel.SetDock(top, Dock.Top);

        var panel = new DockPanel();
        panel.Children.Add(top);
        panel.Children.Add(_image);
        Content = panel;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => Render();
        _timer.Start();

        Loaded += async (_, _) =>
        {
            // Если адрес пришёл аргументами — подключаемся сразу, иначе ждём ввода.
            if (!string.IsNullOrWhiteSpace(host) && password.Length > 0)
            {
                await ConnectAsync();
            }
        };

        Closed += async (_, _) => await ShutdownAsync();
    }

    /// <summary>Разбирает аргументы командной строки режима просмотра.</summary>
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

    /// <summary>Создаёт окно клиента: пустые адрес и пароль означают «спросить у пользователя».</summary>
    public static V2ViewWindow Create(string? host = null, int port = 0, string? password = null)
        => new(host ?? string.Empty, port, password ?? string.Empty);

    private async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }

        var host = _hostBox.Text.Trim();
        var password = _passwordBox.Password;
        if (host.Length == 0 || !int.TryParse(_portBox.Text.Trim(), out var port) ||
            port is <= 0 or > 65535 || password.Length == 0)
        {
            _status.Text = "Нужны адрес сервера, порт и пароль.";
            return;
        }

        if (_session is not null)
        {
            await ShutdownSessionAsync();
            _bitmap = null;
            _image.Source = null;
        }

        _connecting = true;
        _connectButton.IsEnabled = false;
        try
        {
            _status.Text = $"Вход на {host}:{port}…";
            var (session, error) = await V2ViewSession.ConnectAsync(host, port, password, CancellationToken.None);

            if (session is null)
            {
                _status.Text = $"Не удалось подключиться: {error}";
                Log.Warn($"Клиент v2: {error}", nameof(V2ViewWindow));
                return;
            }

            _session = session;
            Title = $"RemoteControl v2 — просмотр {host}:{port}";
            session.ScreenChanged += OnScreenChanged;
            session.Closed += reason => Dispatcher.BeginInvoke(() =>
            {
                _status.Text = $"Сеанс завершён: {reason}";
            });

            _status.Text = "Ожидание кадров…";
            Log.Info($"Клиент v2: подключено к {host}:{port}", nameof(V2ViewWindow));
        }
        catch (Exception ex)
        {
            _status.Text = $"Ошибка подключения: {ex.Message}";
            Log.Warn($"Клиент v2: {ex.Message}", nameof(V2ViewWindow));
        }
        finally
        {
            _connecting = false;
            _connectButton.IsEnabled = true;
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
            Log.Warn($"Клиент v2: отрисовка: {ex.Message}", nameof(V2ViewWindow));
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

        if (_framesShown % 30 == 0 && session.Screen is { } screen)
        {
            _status.Text = $"Экран {screen.ImageWidth}×{screen.ImageHeight}: кадров {_framesShown}, " +
                           $"тайлов применено {receiver.TilesApplied}, отброшено {receiver.TilesDropped}";
        }
    }

    private async Task ShutdownAsync()
    {
        _timer.Stop();
        await ShutdownSessionAsync();
    }

    private async Task ShutdownSessionAsync()
    {
        if (_session is null)
        {
            return;
        }

        var session = _session;
        _session = null;
        session.ScreenChanged -= OnScreenChanged;
        await session.DisposeAsync();
    }
}
