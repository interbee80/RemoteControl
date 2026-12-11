using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using RemoteControl.Client.Services;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Discovery;

namespace RemoteControl.Client.Views;

/// <summary>
/// Окно поиска серверов в локальной сети: клиент рассылает UDP-запрос на порт обнаружения
/// и показывает серверы, которые ответили.
/// </summary>
public partial class DiscoveryWindow : Window
{
    private readonly ObservableCollection<DiscoveryResult> _servers = [];
    private CancellationTokenSource? _scanCts;
    private bool _scanning;

    public DiscoveryWindow(int discoveryPort, double timeoutSeconds, bool connectSingle)
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);

        ServerList.ItemsSource = _servers;
        PortBox.Text = (discoveryPort is > 0 and < 65536 ? discoveryPort : DiscoveryProtocol.DefaultPort)
            .ToString(CultureInfo.InvariantCulture);
        TimeoutSlider.Value = Math.Clamp(timeoutSeconds, 1, 10);
        TimeoutValue.Text = TimeoutSlider.Value.ToString("0.#", CultureInfo.InvariantCulture);
        ConnectSingleCheck.IsChecked = connectSingle;

        TimeoutSlider.ValueChanged += (_, e) =>
            TimeoutValue.Text = e.NewValue.ToString("0.#", CultureInfo.InvariantCulture);

        Loaded += (_, _) => PortBox.Focus();
    }

    /// <summary>Выбранные серверы (для создания профилей сеансов).</summary>
    public List<DiscoveryResult> SelectedServers { get; } = [];

    public int DiscoveryPort { get; private set; } = DiscoveryProtocol.DefaultPort;

    public double TimeoutSeconds { get; private set; } = 2.5;

    public bool ConnectSingle { get; private set; }

    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync().ConfigureAwait(true);

    private async Task ScanAsync()
    {
        if (_scanning)
        {
            return;
        }

        if (!int.TryParse(PortBox.Text, out var port) || port is <= 0 or > 65535)
        {
            MessageBox.Show("Укажите корректный порт поиска (1…65535).", "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DiscoveryPort = port;
        TimeoutSeconds = TimeoutSlider.Value;

        _servers.Clear();
        _scanning = true;
        ScanButton.IsEnabled = false;
        CancelScanButton.IsEnabled = true;
        StatusText.Text = "Поиск серверов…";

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();

        // Ответы приходят на UI-поток: Progress создаётся здесь и захватывает контекст.
        var progress = new Progress<DiscoveryResult>(result =>
        {
            // Один и тот же сервер может ответить с нескольких адресов — оставляем первый.
            var duplicate = _servers.FirstOrDefault(existing =>
                string.Equals(existing.Response.Machine, result.Response.Machine, StringComparison.OrdinalIgnoreCase) &&
                existing.Response.Port == result.Response.Port);
            if (duplicate is not null)
            {
                StatusText.Text = $"Найдено серверов: {_servers.Count}";
                return;
            }

            _servers.Add(result);
            StatusText.Text = $"Найдено серверов: {_servers.Count}";
        });

        try
        {
            var options = new DiscoveryScanOptions
            {
                Port = port,
                Timeout = TimeSpan.FromSeconds(TimeoutSlider.Value),
                Attempts = 3,
                ClientName = Environment.MachineName,
                ClientVersion = typeof(DiscoveryWindow).Assembly.GetName().Version?.ToString(),
            };

            var results = await DiscoveryScanner.ScanAsync(options, progress, _scanCts.Token)
                .ConfigureAwait(true);

            StatusText.Text = results.Count == 0
                ? $"Серверы не найдены на порту {port}. Проверьте, что служба запущена и разрешён UDP {port} " +
                  "(правило фаервола на сервере), а также что клиент и сервер в одной подсети."
                : $"Поиск завершён: найдено {_servers.Count} серверов.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Поиск прерван.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка поиска: " + ex.Message;
            Log.Warn($"Поиск серверов: {ex.Message}", nameof(DiscoveryWindow));
        }
        finally
        {
            _scanning = false;
            ScanButton.IsEnabled = true;
            CancelScanButton.IsEnabled = false;
        }
    }

    private void OnCancelScan(object sender, RoutedEventArgs e)
    {
        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private void OnServerDoubleClick(object sender, MouseButtonEventArgs e) => OnAccept(sender, e);

    private void OnAccept(object sender, RoutedEventArgs e)
    {
        SelectedServers.Clear();

        if (ServerList.SelectedItems.Count > 0)
        {
            foreach (var item in ServerList.SelectedItems)
            {
                if (item is DiscoveryResult result)
                {
                    SelectedServers.Add(result);
                }
            }
        }
        else if (_servers.Count == 1)
        {
            SelectedServers.Add(_servers[0]);
        }
        else if (_servers.Count > 1)
        {
            MessageBox.Show("Выберите один или несколько серверов в списке.", "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        else
        {
            MessageBox.Show("Сначала выполните поиск — список серверов пуст.", "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ConnectSingle = ConnectSingleCheck.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
        }
        catch
        {
            // ignore
        }

        _scanCts = null;
        base.OnClosed(e);
    }
}
