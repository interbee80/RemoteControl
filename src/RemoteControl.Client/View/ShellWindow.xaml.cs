using RemoteControl.Core.Protocol.V2.Enums;
using System.Windows.Controls;
using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Client.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using RemoteControl.Client.Extension;
using RemoteControl.Client.Interactive;
using System.Windows;
using System.Windows.Input;

namespace RemoteControl.Client.View;

/// <summary>
/// Окно клиента: сверху меню, слева плитки подключений, справа вкладки текущих сеансов.
/// </summary>
/// <remarks>
/// Вся раскладка описана стилями из <c>Themes\Styles.xaml</c>, поэтому на элементах разметки
/// нет отступов и размеров. Код окна держит только то, что нельзя связать: пароль
/// (<see cref="System.Windows.Controls.PasswordBox"/> не поддерживает привязку), диалог
/// редактирования подключения и горячие клавиши списка.
/// </remarks>
public partial class ShellWindow : Window
{
    private readonly ShellViewModel _viewModel;

    /// <summary>Сеансы, за снятием захвата которых окно уже следит.</summary>
    private readonly HashSet<ActiveSession> _captureWatched = [];

    private readonly IMouseClip _mouseClip;

    private readonly Core.Configuration.GlobalConfig _config;

    public ShellWindow(IMouseClip mouseClip, ShellViewModel viewModel,
        Core.Configuration.GlobalConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _mouseClip = mouseClip ?? throw new ArgumentNullException(nameof(mouseClip));
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        this.UseDarkTitleBar();

        _viewModel = viewModel;
        _viewModel.RequestConnectionEdit = existing => ConnectionEditorWindow.Show(this, existing);

        DataContext = _viewModel;

        // Смена вкладки, уход окна в фон и закрытие — курсор освобождается вместе с захватом.
        Deactivated += (_, _) => _mouseClip.Release();
        Closed += async (_, _) =>
        {
            _mouseClip.Release();
            await _viewModel.ShutdownAsync();
        };
    }

    /// <summary>Фокус пришёл на область экрана — включаем перехват клавиатуры.</summary>
    private void OnScreenGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Image { DataContext: ActiveSession session })
        {
            session.CaptureKeyboard();
        }
    }

    /// <summary>Фокус ушёл с области экрана — перехват снимается, нажатое отпускается.</summary>
    private void OnScreenLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Image { DataContext: ActiveSession session })
        {
            session.ReleaseKeyboard();
            _mouseClip.Release();
        }
    }

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not ActiveSession session)
        {
            return;
        }

        if (ScreenPointer.TryMap(image, e.GetPosition(image), out var x, out var y))
        {
            session.SendMouseMove(x, y);
        }
    }
    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not ActiveSession session)
        {
            return;
        }

        if (ScreenPointer.ToMouseButtonKind(e.ChangedButton) is not { } button ||
            !ScreenPointer.TryMap(image, e.GetPosition(image), out var x, out var y))
        {
            return;
        }

        session.SendMouseButton(x, y, button, MouseButtonAction.Down);
        image.CaptureMouse();

        // Фокус — на поверхности экрана, и сразу включаем перехват: если фокус по какой-то
        // причине не встанет, клавиши всё равно должны уйти на сервер.
        image.Focus();
        session.CaptureKeyboard();

        // Пока ввод у этого сеанса, курсор не выходит за картинку: иначе он теряется на
        // локальных окнах, и «перетаскивание» на удалённой машине обрывается.
        if (session.KeyboardCaptured)
        {
            _mouseClip.Clip(image);
        }

        // Выход по Ctrl+Alt+Shift+Q снимает захват у сеанса, а курсор отпускает окно: следим
        // один раз на сеанс, чтобы после выхода указатель снова был свободен сразу.
        if (_captureWatched.Add(session))
        {
            session.CaptureChanged += captured =>
            {
                if (!captured)
                {
                    _mouseClip.Release();
                }
            };
        }
        e.Handled = true;
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not ActiveSession session)
        {
            return;
        }

        if (ScreenPointer.ToMouseButtonKind(e.ChangedButton) is not { } button ||
            !ScreenPointer.TryMap(image, e.GetPosition(image), out var x, out var y))
        {
            return;
        }

        session.SendMouseButton(x, y, button, MouseButtonAction.Up);
        image.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not ActiveSession session)
        {
            return;
        }

        if (ScreenPointer.TryMap(image, e.GetPosition(image), out var x, out var y))
        {
            session.SendMouseWheel(x, y, e.Delta);
        }

        e.Handled = true;
    }

    private void OnConnectionDoubleClick(object sender, MouseButtonEventArgs e)
        => _ = _viewModel.ConnectAsync();

    /// <summary>Файл → Настройки: общие настройки приложения.</summary>
    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_config) { Owner = this };
        window.ShowDialog();
    }

    private void OnContextConnect(object sender, RoutedEventArgs e)
    {
        if (GetConnection(sender) is { } connection)
        {
            _viewModel.SelectedConnection = connection;
        }

        _ = _viewModel.ConnectAsync();
    }

    private void OnContextEdit(object sender, RoutedEventArgs e)
        => _viewModel.EditConnection(GetConnection(sender));

    /// <summary>Обновление сервера из списка подключений: при необходимости сначала вход.</summary>
    private void OnContextUpdateServer(object sender, RoutedEventArgs e)
        => _ = _viewModel.UpdateServerOfAsync(GetConnection(sender));

    private void OnContextDelete(object sender, RoutedEventArgs e)
        => _viewModel.DeleteConnection(GetConnection(sender));

    /// <summary>Элемент списка, на котором открыли контекстное меню.</summary>
    private static SavedConnection? GetConnection(object sender)
        => (sender as FrameworkElement)?.DataContext as SavedConnection;

    private void OnConnectionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = _viewModel.ConnectAsync();
        }
    }
}
