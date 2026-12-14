using System.Collections.ObjectModel;
using RemoteControl.Client.ViewModels;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Client.Shell;

/// <summary>
/// Оболочка клиента: слева список подключений, справа — текущие подключения вкладками.
/// </summary>
/// <remarks>
/// Список подключений хранится без паролей: пароль вводится при подключении и живёт только
/// в памяти. Одно и то же подключение повторно не открывается — вместо второй вкладки
/// выбирается уже открытая.
/// </remarks>
public sealed class ShellViewModel : ViewModelBase
{
    private readonly ConnectionBook _book = new();

    private SavedConnection? _selectedConnection;
    private ActiveSession? _activeSession;
    private string _newName = string.Empty;
    private string _newHost = "127.0.0.1";
    private string _newPort = "7451";
    private string _status = "Готово";
    private bool _isConnecting;

    public ShellViewModel()
    {
        // Сначала команды, потом выделение: сеттер выделения пересчитывает доступность команд.
        ConnectCommand = new RelayCommand(_ => _ = ConnectAsync(), _ => CanConnect);
        AddCommand = new RelayCommand(_ => AddConnection());
        RemoveCommand = new RelayCommand(_ => RemoveConnection(), _ => SelectedConnection is not null);
        CloseSessionCommand = new RelayCommand(_ => _ = CloseActiveAsync(), _ => ActiveSession is not null);

        foreach (var connection in _book.Load())
        {
            Connections.Add(connection);
        }

        SelectedConnection = Connections.FirstOrDefault();
    }

    /// <summary>Сохранённые подключения.</summary>
    public ObservableCollection<SavedConnection> Connections { get; } = [];

    /// <summary>Открытые подключения (вкладки).</summary>
    public ObservableCollection<ActiveSession> Sessions { get; } = [];

    /// <summary>Выбранное в списке подключение.</summary>
    public SavedConnection? SelectedConnection
    {
        get => _selectedConnection;
        set
        {
            if (SetProperty(ref _selectedConnection, value))
            {
                UpdateCommands();
            }
        }
    }

    /// <summary>Текущее (выбранная вкладка) подключение.</summary>
    public ActiveSession? ActiveSession
    {
        get => _activeSession;
        set
        {
            if (SetProperty(ref _activeSession, value))
            {
                UpdateCommands();
            }
        }
    }

    /// <summary>Имя для нового подключения.</summary>
    public string NewName
    {
        get => _newName;
        set => SetProperty(ref _newName, value);
    }

    /// <summary>Адрес для нового подключения.</summary>
    public string NewHost
    {
        get => _newHost;
        set => SetProperty(ref _newHost, value);
    }

    /// <summary>Порт для нового подключения.</summary>
    public string NewPort
    {
        get => _newPort;
        set => SetProperty(ref _newPort, value);
    }

    /// <summary>Строка состояния приложения.</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>Команда «Подключиться».</summary>
    public RelayCommand ConnectCommand { get; } = null!;

    /// <summary>Команда «Добавить в список».</summary>
    public RelayCommand AddCommand { get; } = null!;

    /// <summary>Команда «Удалить из списка».</summary>
    public RelayCommand RemoveCommand { get; } = null!;

    /// <summary>Команда «Закрыть подключение».</summary>
    public RelayCommand CloseSessionCommand { get; } = null!;

    private bool CanConnect => SelectedConnection is not null && !_isConnecting;

    /// <summary>Пароль для подключения: вводится при нажатии «Подключиться», не хранится.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Подключается к выбранному серверу и открывает вкладку.</summary>
    public async Task ConnectAsync()
    {
        var target = SelectedConnection;
        if (target is null || _isConnecting)
        {
            return;
        }

        if (Password.Length == 0)
        {
            Status = "Введите пароль сервера.";
            return;
        }

        // Одно подключение — одна вкладка: повторное нажатие переключает на открытую.
        var existing = Sessions.FirstOrDefault(session =>
            string.Equals(session.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
            session.Port == target.Port);
        if (existing is not null)
        {
            ActiveSession = existing;
            Status = $"Подключение {existing.Title} уже открыто.";
            return;
        }

        _isConnecting = true;
        UpdateCommands();
        Status = $"Подключение к {target.Host}:{target.Port}…";

        var session = new ActiveSession(target.Host, target.Port, target.Name.Length > 0 ? target.Name : target.Caption);
        Sessions.Add(session);
        ActiveSession = session;

        try
        {
            await session.ConnectAsync(Password);
            Status = session.IsConnected
                ? $"Подключено: {session.Title}"
                : session.Status;
        }
        finally
        {
            _isConnecting = false;
            UpdateCommands();
        }

        if (!session.IsConnected)
        {
            Sessions.Remove(session);
            ActiveSession = Sessions.LastOrDefault();
        }
    }

    private void AddConnection()
    {
        var host = NewHost.Trim();
        if (host.Length == 0 || !int.TryParse(NewPort.Trim(), out var port) || port is <= 0 or > 65535)
        {
            Status = "Для добавления нужны адрес и корректный порт.";
            return;
        }

        var name = NewName.Trim();
        var existing = Connections.FirstOrDefault(connection =>
            string.Equals(connection.Host, host, StringComparison.OrdinalIgnoreCase) && connection.Port == port);
        if (existing is not null)
        {
            Status = $"Подключение {existing.Caption} уже есть в списке.";
            SelectedConnection = existing;
            return;
        }

        var connection = new SavedConnection { Name = name, Host = host, Port = port };
        Connections.Add(connection);
        SelectedConnection = connection;
        NewName = string.Empty;
        SaveBook();
        Status = $"Добавлено: {connection.Caption}";
    }

    private void RemoveConnection()
    {
        var target = SelectedConnection;
        if (target is null)
        {
            return;
        }

        Connections.Remove(target);
        SelectedConnection = Connections.FirstOrDefault();
        SaveBook();
        Status = $"Удалено из списка: {target.Caption}";
    }

    /// <summary>Закрывает текущее подключение.</summary>
    public async Task CloseActiveAsync()
    {
        var session = ActiveSession;
        if (session is null)
        {
            return;
        }

        await session.DisposeAsync();
        Sessions.Remove(session);
        ActiveSession = Sessions.LastOrDefault();
        Status = $"Закрыто: {session.Title}";
    }

    /// <summary>Закрывает все подключения (выход из приложения).</summary>
    public async Task ShutdownAsync()
    {
        foreach (var session in Sessions.ToList())
        {
            await session.DisposeAsync();
        }

        Sessions.Clear();
        ActiveSession = null;
        Log.Info("Оболочка клиента завершена.", nameof(ShellViewModel));
    }

    private void SaveBook() => _book.Save(Connections);

    private void UpdateCommands()
    {
        ConnectCommand.Refresh();
        RemoveCommand.Refresh();
        CloseSessionCommand.Refresh();
    }
}
