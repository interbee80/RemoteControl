using System.Windows;
using System.Windows.Input;
using RemoteControl.Client.Services;

namespace RemoteControl.Client.Views;

/// <summary>Небольшой диалог ввода пароля (без сторонних библиотек).</summary>
public partial class PasswordPromptWindow : Window
{
    private PasswordPromptWindow(string title, string prompt, bool showRemember)
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);
        Title = title;
        PromptText.Text = prompt;
        RememberCheck.Visibility = showRemember ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => PasswordInput.Focus();
    }

    /// <summary>Показать диалог. Возвращает null, если пользователь отменил ввод.</summary>
    public static string? Ask(string title, string prompt, bool showRemember = true)
    {
        var window = new PasswordPromptWindow(title, prompt, showRemember)
        {
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true ? window.PasswordInput.Password : null;
    }

    public static (string? Password, bool Remember)? AskWithRemember(string title, string prompt)
    {
        var window = new PasswordPromptWindow(title, prompt, showRemember: true)
        {
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return null;
        }

        return (window.PasswordInput.Password, window.RememberCheck.IsChecked == true);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DialogResult = true;
            Close();
        }
    }
}
