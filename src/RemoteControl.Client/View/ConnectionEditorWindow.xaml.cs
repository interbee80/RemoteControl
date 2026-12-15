using RemoteControl.Client.Models;
using RemoteControl.Client.Extension;
using System.Windows;

namespace RemoteControl.Client.View;

/// <summary>
/// Окно параметров подключения: имя, адрес, порт, пароль.
/// </summary>
/// <remarks>
/// Единственное место, где меняются данные подключения. Одно окно на оба случая: добавить —
/// пустые поля, редактировать — значения из модели. Пароль сохраняется в модели без
/// шифрования (пока так решено), поэтому в окне он показан закрытыми точками и возвращается
/// только в новой модели: исходную меняет вызывающий.
/// </remarks>
public partial class ConnectionEditorWindow : Window
{
    private ConnectionEditorWindow()
    {
        InitializeComponent();
        this.Ext();
    }

    private SavedConnection? Result { get; set; }

    /// <summary>
    /// Показывает окно и возвращает новую модель подключения или <c>null</c>, если пользователь
    /// отказался.
    /// </summary>
    public static SavedConnection? Show(Window owner, SavedConnection? existing)
    {
        var window = new ConnectionEditorWindow
        {
            Owner = owner,
            Title = existing is null ? "Новое подключение" : "Параметры подключения",
        };

        window.NameInput.Text = existing?.Name ?? string.Empty;
        window.HostInput.Text = existing?.Host ?? "127.0.0.1";
        window.PortInput.Text = (existing?.Port ?? 7451).ToString();
        window.PasswordInput.Password = existing?.Password ?? string.Empty;
        window.HintText.Text = string.Empty;

        return window.ShowDialog() == true ? window.Result : null;
    }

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

        if (PasswordInput.Password.Length == 0)
        {
            HintText.Text = "Укажите пароль сервера.";
            PasswordInput.Focus();
            return;
        }

        Result = new SavedConnection
        {
            Name = NameInput.Text.Trim(),
            Host = host,
            Port = port,
            Password = PasswordInput.Password,
        };

        DialogResult = true;
    }
}
