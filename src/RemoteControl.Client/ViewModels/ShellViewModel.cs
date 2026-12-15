using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Core.Mvvm;
using System.Collections.ObjectModel;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Client.ViewModels;

/// <summary>
/// Оболочка клиента: слева плитки подключений, справа текущие подключения вкладками.
/// </summary>
/// <remarks>
/// Все данные подключения живут в <see cref="SavedConnection"/> — плитка показывает их же, и
/// больше слева ничего нет. Параметры меняются в отдельном окне через
/// <see cref="RequestConnectionEdit"/>: модель сама окон не создаёт.
/// </remarks>
public sealed class ShellViewModel : ObservableObject
{
    private readonly ConnectionBook _book = new();

    private SavedConnection? _selectedConnection;
    private ActiveSession? _activeSession;
    private string _status = "Готово";
    private bool _isConnecting;

    public ShellViewModel()
    {
        // Сначала команды, потом выделение: сеттер выделения пересчитывает доступность команд.
        ConnectCommand = new RelayCommand(_ => _ = ConnectAsync(), _ => CanConnect);
        AddCommand = new RelayCommand(_ => AddConnection());
        EditCommand = new RelayCommand(parameter => EditConnection(parameter as SavedConnection),
            parameter => (parameter as SavedConnection ?? SelectedConnection) is not null);
        DeleteCommand = new RelayCommand(parameter => DeleteConnection(parameter as SavedConnection),
            parameter => (parameter as SavedConnection ?? SelectedConnection) is not null);
        CloseSessionCommand = new RelayCommand(parameter => _ = CloseSessionAsync(parameter as ActiveSession));
        UpdateServerCommand = new RelayCommand(_ => _ = UpdateServerAsync(), _ => ActiveSession?.IsConnected == true);

        foreach (var connection in _book.Load())
        {
            Connections.Add(connection);
        }

        SelectedConnection = Connections.FirstOrDefault();
    }

    /// <summary>Сохранённые подключения — они же плитки.</summary>
    public ObservableCollection<SavedConnection> Connections { get; } = [];

    /// <summary>Открытые подключения (вкладки).</summary>
    public ObservableCollection<ActiveSession> Sessions { get; } = [];

    /// <summary>Выбранная плитка.</summary>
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

    /// <summary>Строка состояния приложения.</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>Команда «Подключиться».</summary>
    public RelayCommand ConnectCommand { get; } = null!;

    /// <summary>Команда «Добавить подключение».</summary>
    public RelayCommand AddCommand { get; } = null!;

    /// <summary>Команда «Параметры подключения» (параметр — плитка).</summary>
    public RelayCommand EditCommand { get; } = null!;

    /// <summary>Команда «Удалить подключение» (параметр — плитка).</summary>
    public RelayCommand DeleteCommand { get; } = null!;

    /// <summary>Команда «Обновить сервер»: отправляет встроенный пакет обновления.</summary>
    public RelayCommand UpdateServerCommand { get; } = null!;

    /// <summary>Команда «Закрыть подключение».</summary>
    public RelayCommand CloseSessionCommand { get; } = null!;

    /// <summary>
    /// Запрос параметров подключения: окно ставит этот делегат, модель только просит.
    /// Возвращает новую модель или <c>null</c>, если пользователь отказался.
    /// </summary>
    public Func<SavedConnection?, SavedConnection?>? RequestConnectionEdit { get; set; }

    private bool CanConnect => SelectedConnection is not null && !_isConnecting;

    /// <summary>Подключается к выбранной плитке и открывает вкладку.</summary>
    public async Task ConnectAsync()
    {
        var target = SelectedConnection;
        if (target is null || _isConnecting)
        {
            return;
        }

        // Пароля нет — просим параметры, и если их сохранили, подключаемся уже с ними.
        if (!target.HasCredentials)
        {
            var edited = EditConnection(target);
            if (edited is null)
            {
                Status = "Нет данных для входа: откройте параметры подключения.";
                return;
            }

            target = edited;
        }


        _isConnecting = true;
        UpdateCommands();
        Status = $"Подключение к {target.Address}…";

        var session = new ActiveSession(target.Host, target.Port, NextTitle(target.Caption));
        Sessions.Add(session);
        ActiveSession = session;

        try
        {
            await session.ConnectAsync(target.Password);
            Status = session.IsConnected ? $"Подключено: {session.Title}" : session.Status;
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

    /// <summary>Добавляет подключение через окно параметров.</summary>
    public void AddConnection()
    {
        var values = RequestConnectionEdit?.Invoke(null);
        if (values is null)
        {
            return;
        }

        var existing = Connections.FirstOrDefault(connection =>
            string.Equals(connection.Host, values.Host, StringComparison.OrdinalIgnoreCase) &&
            connection.Port == values.Port);
        if (existing is not null)
        {
            Status = $"Подключение «{existing.Caption}» уже есть в списке.";
            SelectedConnection = existing;
            return;
        }

        Connections.Add(values);
        SelectedConnection = values;
        SaveBook();
        Status = $"Добавлено: {values.Caption}";
    }

    /// <summary>Меняет параметры подключения; возвращает обновлённую модель.</summary>
    public SavedConnection? EditConnection(SavedConnection? target)
    {
        target ??= SelectedConnection;
        if (target is null)
        {
            return null;
        }

        var values = RequestConnectionEdit?.Invoke(target);
        if (values is null)
        {
            return null;
        }

        target.Name = values.Name;
        target.Host = values.Host;
        target.Port = values.Port;
        target.LoginType = values.LoginType;
        target.UserName = values.UserName;
        target.KeyBase64 = values.KeyBase64;
        target.Password = values.Password;

        SelectedConnection = target;
        SaveBook();
        Status = $"Параметры сохранены: {target.Caption}";
        return target;
    }

    /// <summary>Удаляет подключение из списка.</summary>
    public void DeleteConnection(SavedConnection? target)
    {
        target ??= SelectedConnection;
        if (target is null)
        {
            return;
        }

        Connections.Remove(target);
        SelectedConnection = Connections.FirstOrDefault();
        SaveBook();
        Status = $"Удалено из списка: {target.Caption}";
    }

    /// <summary>Закрывает вкладку сессии (или текущую, если вкладка не указана).</summary>
    /// <summary>Отправляет на сервер встроенный пакет обновления.</summary>
    public async Task UpdateServerAsync()
    {
        var session = ActiveSession;
        if (session is null)
        {
            return;
        }

        var version = ServerUpdater.EmbeddedVersion;
        Status = version is null
            ? "Обновление недоступно: клиент собран без встроенного пакета."
            : $"Отправляю обновление {version}…";

        var result = await session.UpdateServerAsync();
        Status = result.Message;
        UpdateCommands();
    }

    public async Task CloseSessionAsync(ActiveSession? session)
    {
        session ??= ActiveSession;
        if (session is null)
        {
            return;
        }

        var index = Sessions.IndexOf(session);

        await session.DisposeAsync();
        Sessions.Remove(session);

        // Выбираем соседнюю вкладку: следующую по списку или предыдущую, если закрыли последнюю.
        if (Sessions.Count > 0)
        {
            ActiveSession = Sessions[Math.Min(index, Sessions.Count - 1)];
        }
        else
        {
            ActiveSession = null;
        }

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

    /// <summary>Заголовок, которого ещё нет среди открытых вкладок одной конфигурации.</summary>
    private string NextTitle(string caption)
    {
        if (Sessions.All(session => !string.Equals(session.Title, caption, StringComparison.Ordinal)))
        {
            return caption;
        }

        for (var number = 2; ; number++)
        {
            var candidate = $"{caption} ({number})";
            if (Sessions.All(session => !string.Equals(session.Title, candidate, StringComparison.Ordinal)))
            {
                return candidate;
            }
        }
    }

    private void SaveBook() => _book.Save(Connections);

    private void UpdateCommands()
    {
        ConnectCommand.Refresh();
        EditCommand.Refresh();
        DeleteCommand.Refresh();
        CloseSessionCommand.Refresh();
        UpdateServerCommand.Refresh();
    }
}
