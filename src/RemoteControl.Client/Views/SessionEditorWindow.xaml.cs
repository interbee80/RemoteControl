using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Core.Protocol;

namespace RemoteControl.Client.Views;

/// <summary>Диалог создания и редактирования профиля сеанса.</summary>
public partial class SessionEditorWindow : Window
{
    private readonly SessionProfile _profile;
    private readonly List<KeyEntry> _keys;
    private readonly ClientKeyStore _keyStore = new();
    private bool _loading;

    public SessionEditorWindow(SessionProfile profile, List<KeyEntry> keys, bool isNew)
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);
        _profile = profile;
        _keys = keys;
        DataContext = profile;

        HeaderText.Text = isNew ? "Новый сеанс" : "Параметры сеанса";
        Title = isNew ? "Новый сеанс" : $"Сеанс: {profile.Name}";

        _loading = true;
        KeyCombo.ItemsSource = _keys.ToList();
        SelectAuthMode(profile.AuthMode);
        SelectQuality(profile.QualityPreset);
        QualitySlider.Value = profile.JpegQuality;
        FpsSlider.Value = profile.MaxFps;
        QualityValue.Text = profile.JpegQuality.ToString(CultureInfo.InvariantCulture);
        FpsValue.Text = profile.MaxFps.ToString(CultureInfo.InvariantCulture);
        _loading = false;
        UpdatePanels();
    }

    private void SelectAuthMode(string mode)
    {
        foreach (ComboBoxItem item in AuthModeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
            {
                AuthModeCombo.SelectedItem = item;
                return;
            }
        }

        AuthModeCombo.SelectedIndex = 0;
    }

    private void SelectQuality(string preset)
    {
        foreach (ComboBoxItem item in QualityCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), preset, StringComparison.OrdinalIgnoreCase))
            {
                QualityCombo.SelectedItem = item;
                return;
            }
        }

        QualityCombo.SelectedIndex = 2;
    }

    private void UpdatePanels()
    {
        var mode = (AuthModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "keyfile";
        KeyPanel.Visibility = mode == "keyfile" ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = mode == "password" ? Visibility.Visible : Visibility.Collapsed;
        _profile.AuthMode = mode;
    }

    private void OnAuthModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdatePanels();
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var preset = (QualityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? QualityPresets.Balanced;
        _profile.QualityPreset = preset;

        if (preset == QualityPresets.Custom)
        {
            return;
        }

        var quality = QualityProfileDto.FromPreset(preset);
        _loading = true;
        QualitySlider.Value = quality.JpegQuality;
        FpsSlider.Value = quality.MaxFps;
        QualityValue.Text = quality.JpegQuality.ToString(CultureInfo.InvariantCulture);
        FpsValue.Text = quality.MaxFps.ToString(CultureInfo.InvariantCulture);
        _loading = false;

        _profile.JpegQuality = quality.JpegQuality;
        _profile.MaxFps = quality.MaxFps;
        _profile.Scale = quality.Scale;
    }

    private void OnQualitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || QualityValue is null)
        {
            return;
        }

        var value = (int)Math.Round(e.NewValue);
        QualityValue.Text = value.ToString(CultureInfo.InvariantCulture);
        _profile.JpegQuality = value;
        _profile.QualityPreset = QualityPresets.Custom;
        SelectQuality(QualityPresets.Custom);
    }

    private void OnFpsSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || FpsValue is null)
        {
            return;
        }

        var value = (int)Math.Round(e.NewValue);
        FpsValue.Text = value.ToString(CultureInfo.InvariantCulture);
        _profile.MaxFps = value;
        _profile.QualityPreset = QualityPresets.Custom;
        SelectQuality(QualityPresets.Custom);
    }

    private void OnImportKey(object sender, RoutedEventArgs e)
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
        _keys.AddRange(_keyStore.List());
        KeyCombo.ItemsSource = null;
        KeyCombo.ItemsSource = _keys.ToList();
        _profile.KeyId = entry.KeyId;

        if (!string.IsNullOrEmpty(entry.ServerHost))
        {
            _profile.Host = entry.ServerHost;
            HostTextBoxRefresh();
        }

        if (entry.ServerPort > 0)
        {
            _profile.Port = entry.ServerPort;
            HostTextBoxRefresh();
        }

        if (string.IsNullOrWhiteSpace(_profile.Name) || _profile.Name == "Новый сеанс")
        {
            _profile.Name = entry.DisplayName;
            HostTextBoxRefresh();
        }
    }

    /// <summary>Перечитать значения из модели в поля (после программного изменения).</summary>
    private void HostTextBoxRefresh()
    {
        DataContext = null;
        DataContext = _profile;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_profile.Name))
        {
            MessageBox.Show("Укажите название сеанса.", "RemoteControl");
            return;
        }

        if (string.IsNullOrWhiteSpace(_profile.Host))
        {
            MessageBox.Show("Укажите адрес сервера.", "RemoteControl");
            return;
        }

        if (_profile.Port is <= 0 or > 65535)
        {
            MessageBox.Show("Порт должен быть в диапазоне 1..65535.", "RemoteControl");
            return;
        }

        if (_profile.AuthMode == AuthModes.KeyFile && string.IsNullOrEmpty(_profile.KeyId))
        {
            var answer = MessageBox.Show(
                "Файл-ключ не выбран. Использовать вход по паролю?",
                "RemoteControl", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            _profile.AuthMode = AuthModes.Password;
        }

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
