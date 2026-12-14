using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteControl.Client.Controls;
using RemoteControl.Client.ViewModels;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Client.Views;

/// <summary>
/// Панель удалённого сеанса: просмотр экрана, передача мыши и клавиатуры,
/// управление качеством, звуком и аппаратной блокировкой устройств.
/// </summary>
public partial class RemoteSessionView : UserControl
{
    private readonly LowLevelInputHook _hook = new();
    private RemoteSessionViewModel? _viewModel;
    private bool _controlDown;
    private bool _altDown;
    private bool _shiftDown;

    public RemoteSessionView()
    {
        InitializeComponent();

        Surface.InputEvent += OnSurfaceInput;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        _hook.KeyboardEvent += OnHookKeyboard;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Subscribe(DataContext as RemoteSessionViewModel);

        // Состояние перехвата берём из настроек: по умолчанию он выключен,
        // чтобы открытие сеанса не отбирало клавиатуру у всей системы.
        CaptureKeysCheck.IsChecked = _viewModel?.CaptureSystemKeys ?? false;
        UpdateHookState();
        Surface.Focus();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
        _hook.Uninstall();
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        Subscribe(DataContext as RemoteSessionViewModel);
    }

    private void Subscribe(RemoteSessionViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        Unsubscribe();
        _viewModel = viewModel;

        if (_viewModel is not null)
        {
            _viewModel.FrameUpdated += OnFrameUpdated;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            OnFrameUpdated();
        }
    }

    private void Unsubscribe()
    {
        if (_viewModel is not null)
        {
            _viewModel.FrameUpdated -= OnFrameUpdated;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }
    }

    /// <summary>
    /// Подключились — перехват можно включать по настройке; отключились — снимаем его
    /// немедленно, чтобы клавиатура снова работала обычно.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteSessionViewModel.IsConnected) or nameof(RemoteSessionViewModel.IsConnecting))
        {
            UpdateHookState();
        }
    }

    private void OnFrameUpdated()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(OnFrameUpdated);
            return;
        }

        _viewModel?.RenderInto(Surface);
    }

    private void OnSurfaceInput(InputRecord record) => _viewModel?.SendInput(record);

    // ---------------------------------------------------------------- низкоуровневый хук клавиатуры

    private void UpdateHookState()
    {
        var capture = CaptureKeysCheck.IsChecked == true;
        Surface.HandleKeyboardLocally = !capture;

        // Перехват имеет смысл только при живом подключении: без него клавиши некуда
        // отправлять, а глушить их локально — значит отобрать клавиатуру у всей системы.
        if (!capture || _viewModel is not { IsConnected: true })
        {
            _hook.SuppressLocal = false;
            if (_hook.IsKeyboardHooked)
            {
                _hook.Uninstall();
                Log.Info(capture
                        ? "Перехват клавиш снят: сеанс не подключён."
                        : "Перехват клавиш выключен — клавиатура работает как обычно.",
                    nameof(RemoteSessionView));
            }

            return;
        }

        _hook.SuppressKeyFilter = ShouldSuppressKey;
        if (!_hook.Install(keyboard: true, mouse: false))
        {
            Surface.HandleKeyboardLocally = true;
            CaptureKeysCheck.IsChecked = false;
            Log.Warn("Не удалось установить перехват клавиатуры — используется обычный ввод WPF.",
                nameof(RemoteSessionView));
            return;
        }

        _hook.SuppressLocal = true;
        Log.Info("Перехват клавиш включён: системные комбинации уходят на сервер, пока фокус " +
                 "в области удалённого экрана. Выход — Ctrl+Alt+Shift+Q.",
            nameof(RemoteSessionView));
    }

    /// <summary>
    /// Подавлять клавишу локально можно только когда оператор действительно печатает
    /// в удалённый сеанс: сеанс подключён и фокус ввода — в области удалённого экрана.
    /// Если фокус ушёл на панель инструментов, список сеансов или поле поиска в том же
    /// окне, клавиатура обязана работать локально.
    /// </summary>
    private bool ShouldSuppressKey(int virtualKey)
    {
        // Модификаторы и Q пропускаем всегда: из них собирается аварийный выход.
        if (virtualKey is 0x11 or 0xA2 or 0xA3 or 0x12 or 0xA4 or 0xA5 or 0x10 or 0xA0 or 0xA1 or 0x51)
        {
            return false;
        }

        return IsRemoteScreenFocused;
    }

    /// <summary>
    /// Оператор работает с удалённым экраном: сеанс подключён и фокус ввода находится
    /// в самой области экрана, а не в элементах управления окна.
    /// </summary>
    private bool IsRemoteScreenFocused
        => _viewModel is { IsConnected: true } && Surface.IsKeyboardFocusWithin;

    private void OnCaptureKeysChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CaptureSystemKeys = CaptureKeysCheck.IsChecked == true;
        }

        UpdateHookState();
    }

    private void OnHookKeyboard(int virtualKey, int scanCode, bool isDown, bool isSystem)
    {
        // Локальный «аварийный выход»: Ctrl+Alt+Shift+Q отключает перехват.
        switch (virtualKey)
        {
            case 0x11 or 0xA2 or 0xA3:
                _controlDown = isDown;
                break;
            case 0x12 or 0xA4 or 0xA5:
                _altDown = isDown;
                break;
            case 0x10 or 0xA0 or 0xA1:
                _shiftDown = isDown;
                break;
        }

        if (isDown && virtualKey == 0x51 && _controlDown && _altDown && _shiftDown)
        {
            // Никаких диалоговых окон внутри хука: модальный MessageBox здесь блокирует
            // цикл сообщений и может привести к снятию хука системой.
            CaptureKeysCheck.IsChecked = false;
            UpdateHookState();
            Log.Info("Перехват клавиатуры отключён аварийной комбинацией Ctrl+Alt+Shift+Q.",
                nameof(RemoteSessionView));
            return;
        }

        var viewModel = _viewModel;
        if (viewModel is null || !IsRemoteScreenFocused)
        {
            // Фокус не в области экрана — клавиша принадлежит локальному интерфейсу,
            // на сервер её отправлять нельзя (иначе она сработает дважды).
            return;
        }

        var record = InputRecord.Key(
            isDown ? InputKind.KeyDown : InputKind.KeyUp,
            (ushort)virtualKey,
            (ushort)scanCode,
            KeyMap.IsExtended(virtualKey),
            isSystem,
            Environment.TickCount);

        viewModel.SendInput(record);
    }

    // ---------------------------------------------------------------- кнопки панели

    private void OnToggleFit(object sender, RoutedEventArgs e)
    {
        Surface.StretchToFit = !Surface.StretchToFit;
        FitButton.Content = Surface.StretchToFit ? "Масштаб: вписать" : "Масштаб: 1:1";
        Surface.InvalidateMeasure();
        Surface.InvalidateVisual();
    }

    private void OnToggleFullscreen(object sender, RoutedEventArgs e) => ToggleFullscreen();

    public void ToggleFullscreen()
    {
        var window = Window.GetWindow(this);
        if (window is null)
        {
            return;
        }

        if (window.WindowStyle == WindowStyle.None)
        {
            window.WindowStyle = WindowStyle.SingleBorderWindow;
            window.WindowState = WindowState.Normal;
            window.ResizeMode = ResizeMode.CanResize;
        }
        else
        {
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowStyle = WindowStyle.None;
            window.WindowState = WindowState.Normal;
            window.WindowState = WindowState.Maximized;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }
}
