using System.Windows;
using System.Windows.Input;

namespace RemoteControl.Client.Shell;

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

    public ShellWindow()
    {
        InitializeComponent();
        Services.WindowChrome.UseDarkTitleBar(this);

        _viewModel = new ShellViewModel
        {
            // Модель просит параметры — окно показывает диалог: модель остаётся без окон.
            RequestConnectionEdit = existing => ConnectionEditorWindow.Show(this, existing),
        };

        DataContext = _viewModel;

        Loaded += (_, _) => PasswordInput.Focus();
        Closed += async (_, _) => await _viewModel.ShutdownAsync();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
        => _viewModel.Password = PasswordInput.Password;

    private void OnConnectionDoubleClick(object sender, MouseButtonEventArgs e)
        => _ = _viewModel.ConnectAsync();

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
