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

    /// <summary>Глобальные настройки клиента: проверка «ПК в сети» живёт здесь.</summary>
    private readonly ClientSettings _settings = ClientSettings.LoadOrCreate();

    private readonly ServerPresenceMonitor _presence;

    private SavedConnection? _selectedConnection;
    private ActiveSession? _activeSession;
    private string _status = "Готово";
    private bool _isConnecting;

    private readonly ILoginCommandFactory _loginCommandFactory;
    private readonly IEmbeddedUpdatePackage _updatePackage;

    public ShellViewModel(ILoginCommandFactory loginCommandFactory, IEmbeddedUpdatePackage updatePackage)
    {
        _loginCommandFactory = loginCommandFactory ?? throw new ArgumentNullException(nameof(loginCommandFactory));
        _updatePackage = updatePackage ?? throw new ArgumentNullException(nameof(updatePackage));
        // Сначала команды, потом выделение: сеттер выделения пересчитывает доступность команд.
        ConnectCommand = new RelayCommand(_ => _ = ConnectAsync(), _ => CanConnect);
        AddCommand = new RelayCommand(_ => AddConnection());
        FindInNetworkCommand = new RelayCommand(_ => _ = FindInNetworkAsync());
        EditCommand = new RelayCommand(parameter => EditConnection(parameter as SavedConnection),
            parameter => (parameter as SavedConnection ?? SelectedConnection) is not null);
        DeleteCommand = new RelayCommand(parameter => DeleteConnection(parameter as SavedConnection),
            parameter => (parameter as SavedConnection ?? SelectedConnection) is not null);
        CloseSessionCommand = new RelayCommand(parameter => _ = CloseSessionAsync(parameter as ActiveSession));

        foreach (var connection in _book.Load())
        {
            Connections.Add(connection);
        }

        SelectedConnection = Connections.FirstOrDefault();

        // Проверка «ПК в сети»: сразу при запуске и далее по расписанию из настроек. Состояние
        // обновляется у самих подключений, поэтому разметке ничего передавать не нужно.
        _presence = new ServerPresenceMonitor(_settings);
        _presence.Start(Connections);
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

    /// <summary>Команда «Найти в сети»: широковещательный запрос обнаружения.</summary>
    public RelayCommand FindInNetworkCommand { get; } = null!;

    /// <summary>Команда «Параметры подключения» (параметр — плитка).</summary>
    public RelayCommand EditCommand { get; } = null!;

    /// <summary>Команда «Удалить подключение» (параметр — плитка).</summary>
    public RelayCommand DeleteCommand { get; } = null!;

    /// <summary>Команда «Закрыть подключение».</summary>
    public RelayCommand CloseSessionCommand { get; } = null!;

    /// <summary>
    /// Запрос параметров подключения: окно ставит этот делегат, модель только просит.
    /// Возвращает новую модель или <c>null</c>, если пользователь отказался.
    /// </summary>
    public Func<SavedConnection?, SavedConnection?>? RequestConnectionEdit { get; set; }

    private bool CanConnect => SelectedConnection is not null && !_isConnecting;

    /// <summary>Подключается к выбранной плитке и открывает вкладку.</summary>
    public Task ConnectAsync() => ConnectAsync(SelectedConnection);

    /// <summary>
    /// Подключается к указанному подключению и открывает вкладку. Возвращает сеанс или
    /// <c>null</c>, если подключиться не удалось (причина при этом уже в <see cref="Status"/>).
    /// </summary>
    public async Task<ActiveSession?> ConnectAsync(SavedConnection? connection)
    {
        var target = connection ?? SelectedConnection;
        if (target is null || _isConnecting)
        {
            return null;
        }

        // Пароля нет — просим параметры, и если их сохранили, подключаемся уже с ними.
        if (!target.HasCredentials)
        {
            var edited = EditConnection(target);
            if (edited is null)
            {
                Status = "Нет данных для входа: откройте параметры подключения.";
                return null;
            }

            target = edited;
        }


        // Способ входа выбирает оператор в параметрах подключения: пароль сервера, учётная
        // запись ПК или файл-ключ. Команду собирает отдельное место, модель протокола не знает.
        var login = _loginCommandFactory.TryCreate(target, out var loginError);
        if (login is null)
        {
            Status = $"Нет данных для входа: {loginError}.";
            return null;
        }

        _isConnecting = true;
        UpdateCommands();
        Status = $"Подключение к {target.Address} ({_loginCommandFactory.Describe(login.LoginType)})…";

        var session = new ActiveSession(target.Host, target.Port, NextTitle(target.Caption))
        {
            // Подключение передаём в сеанс: в него пишется версия сервера, полученная при пинге.
            Source = target,
        };
        Sessions.Add(session);
        ActiveSession = session;

        try
        {
            await session.ConnectAsync(login);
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
            return null;
        }

        return session;
    }

    /// <summary>Добавляет подключение через окно параметров.</summary>
    public void AddConnection()
    {
        var values = RequestConnectionEdit?.Invoke(null);
        if (values is null)
        {
            return;
        }

        // Одинаковым считаем подключение, у которого совпадает всё: имя, адрес, порт и способ
        // входа с его данными. Раньше сравнивался только адрес с портом, поэтому нельзя было
        // завести второй вход к тому же серверу (пароль и ключ, две учётные записи) — добавление
        // молча отклонялось, хотя это законная пара плиток.
        var existing = Connections.FirstOrDefault(connection => IsSameConnection(connection, values));
        if (existing is not null)
        {
            Status = $"Такое подключение уже есть в списке: «{existing.Caption}».";
            SelectedConnection = existing;
            return;
        }

        Connections.Add(values);
        SelectedConnection = values;
        SaveBook();
        Status = $"Добавлено: {values.Caption}";
    }

    /// <summary>
    /// Совпадают ли два подключения целиком: имя, адрес, порт, способ входа и его данные.
    /// Совпадение только адреса дубликатом не считается — к одному серверу бывает несколько
    /// входов, и отличаться они могут как способом, так и учётной записью.
    /// </summary>
    private static bool IsSameConnection(SavedConnection left, SavedConnection right)
        => string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase) &&
           left.Port == right.Port &&
           left.LoginType == right.LoginType &&
           string.Equals(left.UserName, right.UserName, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(left.Password, right.Password, StringComparison.Ordinal) &&
           string.Equals(left.KeyBase64, right.KeyBase64, StringComparison.Ordinal);

    /// <summary>
    /// Ищет серверы в сети широковещательным запросом и добавляет найденные в список.
    /// </summary>
    /// <remarks>
    /// Запрос тот же, что и при проверке «ПК в сети», только адресован всей сети сразу.
    /// Добавляются только те, кого ещё нет в списке: повторный поиск не плодит одинаковые плитки.
    /// Данные входа у новой плитки пустые — их вводят при первом подключении.
    /// </remarks>
    public async Task FindInNetworkAsync()
    {
        Status = "Ищу серверы в сети…";
        IReadOnlyList<Core.Discovery.V2.DiscoveryAnswer> answers;
        try
        {
            answers = await Core.Discovery.V2.DiscoveryProbe.ScanAsync(_settings.DiscoveryPort)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Status = $"Поиск в сети не удался: {ex.Message}";
            return;
        }

        var added = 0;
        foreach (var answer in answers)
        {
            var host = answer.Address.ToString();
            var port = answer.Response.Port;
            var exists = Connections.Any(connection =>
                connection.Port == port &&
                string.Equals(connection.Host, host, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                continue;
            }

            Connections.Add(new SavedConnection
            {
                Name = answer.Response.DisplayName,
                Host = host,
                Port = port,
            });
            added++;
        }

        if (added > 0)
        {
            SaveBook();
            SelectedConnection = Connections[^1];
        }

        Status = answers.Count == 0
            ? "В сети никого не нашли: серверы не отвечают на порт обнаружения."
            : $"Найдено серверов: {answers.Count}, добавлено в список: {added}.";
        Log.Info($"Поиск в сети: ответов {answers.Count}, добавлено {added}", nameof(ShellViewModel));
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

    /// <summary>
    /// Обновление сервера прямо из списка подключений. Если сеанс к нему ещё не открыт —
    /// сначала подключаемся: пакет передаётся только по вошедшему соединению, иначе его
    /// пришлось бы отправлять в обход входа, которого нет.
    /// </summary>
    public async Task UpdateServerOfAsync(SavedConnection? connection)
    {
        var target = connection ?? SelectedConnection;
        if (target is null)
        {
            return;
        }

        var session = FindSession(target);
        if (session is null)
        {
            Status = $"Подключение к {target.Address} для обновления…";
            session = await ConnectAsync(target);
            if (session is null)
            {
                return; // причина уже в строке состояния
            }
        }

        await SendUpdateAsync(session);
    }

    /// <summary>
    /// Открытый сеанс к этому подключению (тот же адрес и порт) или <c>null</c>. Отключённый
    /// сеанс не годится: пакет передаётся по живому соединению, поэтому его место займёт новый.
    /// </summary>
    private ActiveSession? FindSession(SavedConnection connection)
        => Sessions.FirstOrDefault(session =>
            session.IsConnected &&
            session.Port == connection.Port &&
            string.Equals(session.Host, connection.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>Передаёт встроенный пакет на сервер и показывает ход в строке состояния.</summary>
    private async Task SendUpdateAsync(ActiveSession session)
    {
        var version = _updatePackage.Version;
        Status = version is null
            ? "Обновление недоступно: клиент собран без встроенного пакета."
            : $"Отправляю обновление {version} на {session.Title}…";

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
        await _presence.DisposeAsync();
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
    }
}
