using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Client.Services;
using Microsoft.Extensions.DependencyInjection;
using RemoteControl.Client.Extension;
using RemoteControl.Client.Interactive;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;

namespace RemoteControl.Client.View;

/// <summary>
/// Окно быстрого просмотра: адрес, порт и пароль в строке сверху, ниже — экран удалённой
/// машины. Открывается флагом <c>--view «адрес» «порт» «пароль»</c>.
/// </summary>
/// <remarks>
/// Это тот же сеанс, что и во вкладках оболочки, но без списка подключений: удобно, когда
/// нужно посмотреть один сервер сразу. Раскладка описана стилями из
/// <c>Themes\Styles.xaml</c>, поэтому на элементах разметки нет отступов и размеров.
/// Перерисовка идёт по таймеру и только при смене версии кадра у приёмника.
/// </remarks>
public partial class V2ViewWindow : Window
{
    private readonly DispatcherTimer _timer;

    private V2ViewSession? _session;
    private WriteableBitmap? _bitmap;
    private long _shownVersion = -1;
    private int _framesShown;
    private bool _connecting;
    private readonly KeyboardCapture _keyboard = new();

    private readonly IMouseClip _mouseClip;

    private V2ViewWindow(IMouseClip mouseClip, string host, int port, string password)
    {
        _mouseClip = mouseClip;
        InitializeComponent();
        this.UseDarkTitleBar();

        if (!string.IsNullOrWhiteSpace(host))
        {
            HostBox.Text = host;
        }

        if (port is > 0 and < 65536)
        {
            PortBox.Text = port.ToString();
        }

        PasswordInput.Password = password;
        StatusText.Text = "Укажите адрес сервера и пароль, затем «Подключиться».";

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _keyboard.KeySent += command => _ = _session?.SendKeyAsync(command);
        _keyboard.ExitRequested += () => _keyboard.Disable();

        _timer.Tick += (_, _) => Render();
        _timer.Start();

        Loaded += async (_, _) =>
        {
            // Если адрес пришёл аргументами — подключаемся сразу, иначе ждём ввода.
            if (!string.IsNullOrWhiteSpace(HostBox.Text) && PasswordInput.Password.Length > 0)
            {
                await ConnectAsync();
            }
        };

        Closed += async (_, _) =>
        {
            _timer.Stop();
            _keyboard.Dispose();
            _mouseClip.Release();
            await ShutdownSessionAsync();
        };
    }

    /// <summary>Разбирает аргументы командной строки режима просмотра.</summary>
    public static bool TryParse(string[] args, out string host, out int port, out string password)
    {
        host = string.Empty;
        port = 0;
        password = string.Empty;

        var index = Array.FindIndex(args, argument =>
            string.Equals(argument, "--view", StringComparison.OrdinalIgnoreCase));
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

    /// <summary>Создаёт окно: пустые адрес и пароль означают «спросить у пользователя».</summary>
    public static V2ViewWindow Create(string? host = null, int port = 0, string? password = null,
        IServiceProvider? services = null)
        => new(services?.GetService(typeof(IMouseClip)) as IMouseClip ?? new MouseClip(), host ?? string.Empty, port, password ?? string.Empty);


    private async void OnConnectClick(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }

        var host = HostBox.Text.Trim();
        var password = PasswordInput.Password;
        if (host.Length == 0 || !int.TryParse(PortBox.Text.Trim(), out var port) ||
            port is <= 0 or > 65535 || password.Length == 0)
        {
            StatusText.Text = "Нужны адрес сервера, порт и пароль.";
            return;
        }

        if (_session is not null)
        {
            await ShutdownSessionAsync();
            _bitmap = null;
            ScreenImage.Source = null;
        }

        _connecting = true;
        try
        {
            StatusText.Text = $"Вход на {host}:{port}…";
            var (session, error) = await V2ViewSession.ConnectAsync(host, port, new LoginCommand(password),
                CancellationToken.None);

            if (session is null)
            {
                StatusText.Text = $"Не удалось подключиться: {error}";
                Log.Warn($"Просмотр v2: {error}", nameof(V2ViewWindow));
                return;
            }

            _session = session;
            Title = $"RemoteControl — просмотр {host}:{port}";
            session.ScreenChanged += OnScreenChanged;
            session.Closed += reason => Dispatcher.BeginInvoke(() =>
            {
                StatusText.Text = $"Сеанс завершён: {reason}";
            });

            StatusText.Text = "Ожидание кадров…";
            Log.Info($"Просмотр v2: подключено к {host}:{port}", nameof(V2ViewWindow));
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Ошибка подключения: {ex.Message}";
            Log.Warn($"Просмотр v2: {ex.Message}", nameof(V2ViewWindow));
        }
        finally
        {
            _connecting = false;
        }
    }

    private void OnScreenGotFocus(object sender, KeyboardFocusChangedEventArgs e)
        => _keyboard.Enable();

    private void OnScreenLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _keyboard.Disable();
        _mouseClip.Release();
    }

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (ScreenPointer.TryMap(ScreenImage, e.GetPosition(ScreenImage), out var x, out var y))
        {
            _session?.SendMouseMoveAsync(x, y);
        }
    }
    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ScreenPointer.ToMouseButtonKind(e.ChangedButton) is not { } button ||
            !ScreenPointer.TryMap(ScreenImage, e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        _session?.SendMouseButtonAsync(x, y, button, MouseButtonAction.Down);
        ScreenImage.CaptureMouse();
        ScreenImage.Focus();
        _keyboard.Enable();
        if (_keyboard.IsEnabled)
        {
            _mouseClip.Clip(ScreenImage);
        }
        e.Handled = true;
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ScreenPointer.ToMouseButtonKind(e.ChangedButton) is not { } button ||
            !ScreenPointer.TryMap(ScreenImage, e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        _session?.SendMouseButtonAsync(x, y, button, MouseButtonAction.Up);
        ScreenImage.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ScreenPointer.TryMap(ScreenImage, e.GetPosition(ScreenImage), out var x, out var y))
        {
            _session?.SendMouseWheelAsync(x, y, e.Delta);
        }

        e.Handled = true;
    }

    private void OnScreenChanged(VideoScreenInfoCommand screen)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _bitmap = new WriteableBitmap(screen.ImageWidth, screen.ImageHeight, 96, 96, PixelFormats.Bgra32, null);
            ScreenImage.Source = _bitmap;
            _shownVersion = -1;
            StatusText.Text = $"Экран {screen.SourceWidth}×{screen.SourceHeight} → " +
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
            StatusText.Text = $"Отрисовка остановлена: {ex.GetType().Name}: {ex.Message}";
            Log.Warn($"Просмотр v2: отрисовка: {ex.Message}", nameof(V2ViewWindow));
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
        if (buffer.Length < receiver.Stride * receiver.Height ||
            bitmap.PixelWidth != receiver.Width || bitmap.PixelHeight != receiver.Height)
        {
            _shownVersion = -1;
            return;
        }

        bitmap.WritePixels(new Int32Rect(0, 0, receiver.Width, receiver.Height), buffer, receiver.Stride, 0);
        _shownVersion = receiver.Version;
        _framesShown++;

        if (_framesShown % 30 == 0)
        {
            StatusText.Text = $"Кадров {_framesShown}, тайлов применено {receiver.TilesApplied}, " +
                              $"отброшено {receiver.TilesDropped}";
        }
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
