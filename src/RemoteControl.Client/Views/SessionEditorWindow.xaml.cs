using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Client.Views;

/// <summary>Диалог создания и редактирования профиля сеанса.</summary>
public partial class SessionEditorWindow : Window
{
    private readonly SessionProfile _profile;
    private bool _loading;

    public SessionEditorWindow(SessionProfile profile, bool isNew)
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);
        _profile = profile;
        DataContext = profile;

        HeaderText.Text = isNew ? "Новый сеанс" : "Параметры сеанса";
        Title = isNew ? "Новый сеанс" : $"Сеанс: {profile.Name}";

        _loading = true;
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
        var mode = (AuthModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? AuthModes.ServerPassword;
        KeyPanel.Visibility = mode == AuthModes.KeyFile ? Visibility.Visible : Visibility.Collapsed;
        AccountPanel.Visibility = mode == AuthModes.WindowsAccount ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = mode == AuthModes.KeyFile ? Visibility.Collapsed : Visibility.Visible;
        _profile.AuthMode = mode;

        if (mode == AuthModes.WindowsAccount && string.IsNullOrWhiteSpace(_profile.UserName))
        {
            _profile.UserName = Environment.UserName;
        }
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

    private void OnPickKeyFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Файл-ключ RemoteControl",
            Filter = "Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var length = new System.IO.FileInfo(dialog.FileName).Length;
        if (length is < 32 or > 256)
        {
            MessageBox.Show(
                $"Размер файла-ключа должен быть от 32 до 256 байт (выбран файл {length} байт).",
                "RemoteControl", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _profile.KeyFilePath = dialog.FileName;
        HostTextBoxRefresh();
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

        if (_profile.AuthMode == AuthModes.KeyFile &&
            (string.IsNullOrWhiteSpace(_profile.KeyFilePath) || !System.IO.File.Exists(_profile.KeyFilePath)))
        {
            MessageBox.Show(
                "Для входа по файлу-ключу выберите файл, который выдал администратор сервера.",
                "RemoteControl", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_profile.AuthMode == AuthModes.WindowsAccount && string.IsNullOrWhiteSpace(_profile.UserName))
        {
            MessageBox.Show("Укажите логин учётной записи администратора сервера.", "RemoteControl");
            return;
        }

        if (!SavePasswordCheck.IsChecked.GetValueOrDefault())
        {
            _profile.ProtectedPassword = null;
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
