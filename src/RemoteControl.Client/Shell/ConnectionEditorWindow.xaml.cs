using System.Windows;

namespace RemoteControl.Client.Shell;

/// <summary>
/// Окно добавления и редактирования подключения: имя, адрес, порт.
/// </summary>
/// <remarks>
/// Одно окно на оба случая: добавить — пустые поля, редактировать — заполненные. Пароль здесь
/// не спрашивается и не хранится: он вводится при подключении.
/// </remarks>
public partial class ConnectionEditorWindow : Window
{
    private ConnectionEditorWindow()
    {
        InitializeComponent();
        Services.WindowChrome.UseDarkTitleBar(this);
    }

    /// <summary>
    /// Показывает окно и возвращает введённые значения или <c>null</c>, если пользователь
    /// отказался.
    /// </summary>
    public static (string Name, string Host, int Port)? Show(Window owner, SavedConnection? existing)
    {
        var window = new ConnectionEditorWindow { Owner = owner, Title = existing is null
            ? "Новое подключение"
            : "Редактирование подключения" };

        window.NameInput.Text = existing?.Name ?? string.Empty;
        window.HostInput.Text = existing?.Host ?? "127.0.0.1";
        window.PortInput.Text = (existing?.Port ?? 7451).ToString();
        window.HintText.Text = string.Empty;

        return window.ShowDialog() == true ? window.Result : null;
    }

    private (string Name, string Host, int Port)? Result { get; set; }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var host = HostInput.Text.Trim();
        if (host.Length == 0)
        {
            HintText.Text = "Укажите адрес сервера.";
            HostInput.Focus();
            return;
        }

        if (!int.TryParse(PortInput.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            HintText.Text = "Порт должен быть числом от 1 до 65535.";
            PortInput.Focus();
            return;
        }

        Result = (NameInput.Text.Trim(), host, port);
        DialogResult = true;
    }
}
