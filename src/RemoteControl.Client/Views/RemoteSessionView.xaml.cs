using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteControl.Client.Controls;
using RemoteControl.Client.ViewModels;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol;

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
            OnFrameUpdated();
        }
    }

    private void Unsubscribe()
    {
        if (_viewModel is not null)
        {
            _viewModel.FrameUpdated -= OnFrameUpdated;
            _viewModel = null;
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

        if (capture)
        {
            if (!_hook.Install(keyboard: true, mouse: false))
            {
                Surface.HandleKeyboardLocally = true;
                CaptureKeysCheck.IsChecked = false;
                Log.Warn("Не удалось установить перехват клавиатуры — используется обычный ввод WPF.",
                    nameof(RemoteSessionView));
            }
            else
            {
                _hook.SuppressLocal = true;
            }
        }
        else
        {
            _hook.Uninstall();
        }
    }

    private void OnCaptureKeysChanged(object sender, RoutedEventArgs e) => UpdateHookState();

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
            CaptureKeysCheck.IsChecked = false;
            UpdateHookState();
            MessageBox.Show("Перехват клавиатуры отключён (Ctrl+Alt+Shift+Q).", "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var viewModel = _viewModel;
        if (viewModel is null || !viewModel.IsConnected)
        {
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

    private void OnDeviceLockClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.ToggleDeviceLockCommand.Execute(null);
        }
    }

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
