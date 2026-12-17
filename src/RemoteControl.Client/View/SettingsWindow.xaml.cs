using System.ComponentModel;
using System.Windows;
using RemoteControl.Core.Configuration;
using RemoteControl.Core.Util;

namespace RemoteControl.Client.View;

/// <summary>
/// Окно общих настроек: то, что действует на все новые сеансы.
/// </summary>
/// <remarks>
/// Значения показываются из того же экземпляра конфига, который работает в приложении, поэтому
/// сохранение меняет и файл, и текущее поведение — перезапуск не нужен. Введённые числа приводятся к
/// допустимым пределам тем же кодом, что и при чтении файла: одна проверка, а не две.
/// </remarks>
public partial class SettingsWindow : Window, INotifyPropertyChanged
{
    private readonly GlobalConfig _config;

    private int _pingIntervalSeconds;

    private int _defaultQualityValue;

    private int _defaultFpsValue;

    private bool _allowControl;

    private string _status = string.Empty;

    public SettingsWindow(GlobalConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));

        _pingIntervalSeconds = config.PingIntervalSeconds;
        _defaultQualityValue = config.DefaultQualityValue;
        _defaultFpsValue = config.DefaultFpsValue;
        _allowControl = config.AllowControl;

        InitializeComponent();
        DataContext = this;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    public int PingIntervalSeconds
    {
        get => _pingIntervalSeconds;
        set => Set(ref _pingIntervalSeconds, value, nameof(PingIntervalSeconds));
    }

    public int DefaultQualityValue
    {
        get => _defaultQualityValue;
        set => Set(ref _defaultQualityValue, value, nameof(DefaultQualityValue));
    }

    public int DefaultFpsValue
    {
        get => _defaultFpsValue;
        set => Set(ref _defaultFpsValue, value, nameof(DefaultFpsValue));
    }

    public bool AllowControl
    {
        get => _allowControl;
        set => Set(ref _allowControl, value, nameof(AllowControl));
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value, nameof(Status));
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var candidate = new GlobalConfig
        {
            PingIntervalSeconds = PingIntervalSeconds,
            DefaultQualityValue = DefaultQualityValue,
            DefaultFpsValue = DefaultFpsValue,
            AllowControl = AllowControl,
        };

        var changes = candidate.Normalize();

        // Меняем именно работающий экземпляр: сеансы читают его, а не файл.
        _config.PingIntervalSeconds = candidate.PingIntervalSeconds;
        _config.DefaultQualityValue = candidate.DefaultQualityValue;
        _config.DefaultFpsValue = candidate.DefaultFpsValue;
        _config.AllowControl = candidate.AllowControl;

        GlobalConfigStore.Save(RcPaths.ClientRoot, _config);

        PingIntervalSeconds = _config.PingIntervalSeconds;
        DefaultQualityValue = _config.DefaultQualityValue;
        DefaultFpsValue = _config.DefaultFpsValue;

        Status = changes.Count == 0
            ? "Сохранено."
            : $"Сохранено, значения приведены к пределам: {string.Join(", ", changes)}.";
    }

    private void Set<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}