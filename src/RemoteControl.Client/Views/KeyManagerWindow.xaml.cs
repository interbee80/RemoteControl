using System.Collections.ObjectModel;
using System.Windows;
using RemoteControl.Client.Services;

namespace RemoteControl.Client.Views;

/// <summary>Управление импортированными файлами-ключами.</summary>
public partial class KeyManagerWindow : Window
{
    private readonly ClientKeyStore _keyStore;
    private readonly ObservableCollection<KeyEntry> _keys;

    public KeyManagerWindow(ObservableCollection<KeyEntry> keys, ClientKeyStore keyStore)
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);
        _keys = keys;
        _keyStore = keyStore;
        KeyList.ItemsSource = _keys;
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Файл-ключ RemoteControl",
            Filter = "Файл-ключ (*.rckey)|*.rckey|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var password = PasswordPromptWindow.Ask("Пароль файла-ключа",
            "Введите пароль файла-ключа (если пароль не задан — оставьте пустым).");
        if (password is null)
        {
            return;
        }

        var entry = _keyStore.Import(dialog.FileName, password, rememberPassword: true, out var error);
        if (entry is null)
        {
            MessageBox.Show("Не удалось импортировать ключ:\n\n" + error, "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _keys.Clear();
        foreach (var key in _keyStore.List())
        {
            _keys.Add(key);
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is not KeyEntry entry)
        {
            return;
        }

        if (MessageBox.Show($"Удалить ключ «{entry.DisplayName}»? Сеансы с этим ключом перестанут подключаться.",
                "RemoteControl", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _keyStore.Delete(entry.KeyId);
        _keys.Remove(entry);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
