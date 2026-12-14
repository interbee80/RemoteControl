using System.Windows;
using System.Windows.Input;
using RemoteControl.Client.Shell;

namespace RemoteControl.Client.Shell;

/// <summary>
/// Окно клиента: список подключений слева, текущие подключения вкладками справа.
/// </summary>
/// <remarks>
/// Вся раскладка описана стилями из <c>Themes\Styles.xaml</c>, поэтому на элементах разметки
/// нет отступов и размеров. Код окна держит только то, что нельзя связать: пароль
/// (<see cref="System.Windows.Controls.PasswordBox"/> не поддерживает привязку) и горячие
/// клавиши списка подключений.
/// </remarks>
public partial class ShellWindow : Window
{
    private readonly ShellViewModel _viewModel;

    public ShellWindow()
    {
        InitializeComponent();

        _viewModel = new ShellViewModel();
        DataContext = _viewModel;

        Loaded += (_, _) => PasswordInput.Focus();
        Closed += async (_, _) => await _viewModel.ShutdownAsync();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
        => _viewModel.Password = PasswordInput.Password;

    private void OnConnectionDoubleClick(object sender, MouseButtonEventArgs e)
        => _ = _viewModel.ConnectAsync();

    private void OnConnectionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = _viewModel.ConnectAsync();
        }
    }
}
