using System.IO;
using System.Windows;
using RemoteControl.Client.Extension;
using RemoteControl.Client.Models;

namespace RemoteControl.Client.View;

/// <summary>
/// Окно параметров подключения: имя, адрес, порт, способ входа и данные под него.
/// </summary>
/// <remarks>
/// Единственное место, где меняются данные подключения. Поля разделены по способу входа
/// (пароль сервера, учётная запись Windows, ключ) и показываются по одному набору за раз.
/// Пароли вводятся в <see cref="System.Windows.Controls.PasswordBox"/> (привязку он не
/// поддерживает), ключ — строкой base64: так он живёт в общей модели, а не отдельным файлом,
/// который можно потерять.
/// </remarks>
public partial class ConnectionEditorWindow : Window
{
    private readonly SavedConnection _edit;

    private ConnectionEditorWindow(SavedConnection edit)
    {
        _edit = edit;
        InitializeComponent();
        this.UseDarkTitleBar();
        DataContext = edit;
    }

    /// <summary>
    /// Показывает окно и возвращает новую модель подключения или <c>null</c>, если пользователь
    /// отказался. Исходную модель меняет вызывающий.
    /// </summary>
    public static SavedConnection? Show(Window owner, SavedConnection? existing)
    {
        var edit = existing is null
            ? new SavedConnection()
            : new SavedConnection
            {
                Name = existing.Name,
                Host = existing.Host,
                Port = existing.Port,
                LoginType = existing.LoginType,
                UserName = existing.UserName,
                KeyBase64 = existing.KeyBase64,
                Password = existing.Password,
            };

        var window = new ConnectionEditorWindow(edit)
        {
            Owner = owner,
            Title = existing is null ? "Новое подключение" : "Параметры подключения",
        };

        // Пароль показываем только в поле выбранного способа входа.
        if (edit.LoginType == ClientLoginType.WindowsAccount)
        {
            window.AccountPasswordInput.Password = edit.Password;
        }
        else
        {
            window.PasswordInput.Password = edit.Password;
        }

        return window.ShowDialog() == true ? edit : null;
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_edit.LoginType == ClientLoginType.ServerPassword)
        {
            _edit.Password = PasswordInput.Password;
        }
    }

    private void OnAccountPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_edit.LoginType == ClientLoginType.WindowsAccount)
        {
            _edit.Password = AccountPasswordInput.Password;
        }
    }

    private void OnLoadKeyFromFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Ключ",
            Filter = "Ключ (*.key)|*.key|Все файлы (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(dialog.FileName);
            if (bytes.Length is < 32 or > 256)
            {
                _edit.Hint = $"Ключ должен быть от 32 до 256 байт, в файле {bytes.Length}.";
                return;
            }

            _edit.KeyBase64 = Convert.ToBase64String(bytes);
            _edit.Hint = $"Ключ загружен: {bytes.Length} байт.";
        }
        catch (Exception ex)
        {
            _edit.Hint = $"Ключ не прочитан: {ex.Message}";
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _edit.Host = _edit.Host.Trim();
        _edit.Name = _edit.Name.Trim();
        _edit.UserName = _edit.UserName.Trim();
        _edit.KeyBase64 = _edit.KeyBase64.Trim();

        if (_edit.Host.Length == 0)
        {
            _edit.Hint = "Укажите адрес сервера.";
            return;
        }

        if (_edit.Port is <= 0 or > 65535)
        {
            _edit.Hint = "Порт должен быть числом от 1 до 65535.";
            return;
        }

        if (!_edit.HasCredentials)
        {
            _edit.Hint = _edit.LoginType switch
            {
                ClientLoginType.ServerPassword => "Укажите пароль сервера.",
                ClientLoginType.WindowsAccount => "Укажите учётную запись и пароль.",
                ClientLoginType.Key => "Вставьте ключ в base64 или загрузите его из файла.",
                _ => "Укажите данные для входа.",
            };
            return;
        }

        _edit.Hint = string.Empty;
        DialogResult = true;
    }
}
