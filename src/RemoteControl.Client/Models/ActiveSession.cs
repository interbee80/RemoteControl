using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Mvvm;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteControl.Client.Extension;
using RemoteControl.Client.Services;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Client.Models;

/// <summary>
/// Активное подключение: сеанс v2, картинка экрана и состояние. Одна вкладка в области
/// текущих подключений.
/// </summary>
/// <remarks>
/// Перерисовка идёт по таймеру и только при смене версии кадра у приёмника: лишних копий
/// буфера в секунду не делается. Экран — только просмотр: ввода в этой версии нет.
/// </remarks>
public sealed class ActiveSession : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly KeyboardCapture _keyboard = new();

    /// <summary>
    /// Отправка настройки канала с задержкой: пока тянут ползунок, значение меняется десятки
    /// раз в секунду, а серверу нужна одна настройка — та, на которой остановились.
    /// </summary>
    private readonly DispatcherTimer _configTimer;

    private int _frameRate = 20;
    private int _jpegQuality = 70;
    private bool _controlEnabled = true;

    /// <summary>
    /// До какого времени строку состояния не трогают служебные сообщения (счётчик кадров).
    /// Иначе ответ на нажатие кнопки живёт доли секунды и его никто не успевает прочитать.
    /// </summary>
    private DateTime _statusHoldUntilUtc;
    private bool _applyingConfig;
    private string _configStatus = "Канал: неизвестно";
    private System.Windows.Input.Cursor? _remoteCursor;
    /// <summary>Последний вид курсора с сервера; null — ещё ни одного не приходило.</summary>
    private CursorType? _remoteCursorShape;

    /// <summary>Параметры входа последнего подключения — чтобы переподключиться после разрыва.</summary>
    private LoginCommand? _lastLogin;

    /// <summary>Сколько попыток переподключения уже сделано — сбрасывается при успехе.</summary>
    private int _reconnectAttempts;

    /// <summary>
    /// Сколько раз пробуем переподключиться. После входа пользователя и смены сеанса серверу
    /// нужно время подняться в новом сеансе, поэтому пяти попыток мало: окно оставалось мёртвым
    /// и приходилось закрывать вкладку руками.
    /// </summary>
    private const int MaxReconnectAttempts = 15;

    /// <summary>Уже идёт цепочка переподключения — вторую не запускаем.</summary>
    private bool _reconnecting;

    /// <summary>Окно/сеанс закрывают сами — переподключаться не нужно.</summary>
    private bool _closing;

    /// <summary>Версия сервера, полученная при пинге.</summary>
    private string _serverVersion = string.Empty;

    private V2ViewSession? _session;
    private WriteableBitmap? _bitmap;
    private long _shownVersion = -1;
    private int _framesShown;

    /// <summary>Последняя версия буфера, которую видел сторож потока видео.</summary>
    private long _lastSeenVersion = -1;

    /// <summary>Когда последний раз приходил новый кадр — по нему ловится замирание.</summary>
    private DateTime _lastFrameUtc = DateTime.UtcNow;

    /// <summary>Когда можно снова просить опорный кадр, чтобы не частить.</summary>
    private DateTime _nextKeyframeRequestUtc;

    /// <summary>О замирании уже сказали в строке состояния.</summary>
    private bool _stallReported;
    private long _lastMoveSentMs;

    /// <summary>Минимальный интервал между перемещениями указателя.</summary>
    private const int MoveIntervalMs = 15;
    private string _status = "Подключение…";
    private ImageSource? _image;
    private bool _keyboardCaptured;
    private bool _isConnected;

    private readonly Core.Configuration.GlobalConfig _config;

    public ActiveSession(string host, int port, string title,
        Core.Configuration.GlobalConfig? config = null)
    {
        _config = config ?? new Core.Configuration.GlobalConfig();
        _frameRate = _config.DefaultFpsValue;
        _jpegQuality = _config.DefaultQualityValue;
        _controlEnabled = _config.AllowControl;
        Host = host;
        Port = port;
        Title = title;

        _keyboard.KeySent += command => Send(protocol => protocol.SendKeyAsync(command));
        _keyboard.StateChanged += enabled =>
        {
            KeyboardCaptured = enabled;
            CaptureChanged?.Invoke(enabled);
        };
        _keyboard.SecureAttentionRequested += SendSecureAttention;

        // Смену языка обрабатываем у себя: перехват не даёт Windows переключить раскладку клиента.
        _keyboard.LayoutToggleRequested += () =>
        {
            var layout = Core.Win32.LayoutSwitcher.SwitchToNext();
            ShowStatus($"Раскладка клиента: {layout}", 3);
        };

        // Кнопка в панели сеанса: то же действие, что и по Ctrl+Alt+Del в перехвате клавиатуры,
        // но доступное всегда — в том числе когда перехват выключен.
        SecureAttentionCommand = new RelayCommand(_ => SendSecureAttention(), _ => IsConnected);
        _keyboard.ExitRequested += () =>
        {
            ReleaseKeyboard();
            Status = "Перехват снят: клавиатура снова ваша (Ctrl+Alt+Shift+Q — выйти в любой момент).";
        };
        _keyboard.Failed += reason => Status = $"Перехват ввода не включён: {reason}";

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => Render();
        _timer.Start();

        _configTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _configTimer.Tick += (_, _) => SendChannelConfig();
    }

    /// <summary>Имя вкладки.</summary>
    public string Title { get; }

    public string Host { get; }

    public int Port { get; }

    /// <summary>Строка состояния: разрешение, кадры, отброшенные тайлы.</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>Картинка экрана.</summary>
    public ImageSource? Image
    {
        get => _image;
        private set => SetProperty(ref _image, value);
    }

    /// <summary>Захват ввода включён или выключен — по нему окно запирает курсор.</summary>
    public event Action<bool>? CaptureChanged;

    /// <summary>
    /// Отправить Ctrl+Alt+Del на удалённую машину: экран блокировки, диспетчер задач, вход.
    /// Доступна только при живом сеансе.
    /// </summary>
    public RelayCommand SecureAttentionCommand { get; }

    /// <summary>
    /// Частота кадров канала. Меняется на ходу: значение уходит на сервер, тот сразу
    /// перестраивает насос кадров и присылает обратно то, что применил.
    /// </summary>
    public int FrameRate
    {
        get => _frameRate;
        set
        {
            if (SetProperty(ref _frameRate, value))
            {
                QueueConfig();
            }
        }
    }

    /// <summary>Качество JPEG канала: меняется на ходу так же, как частота кадров.</summary>
    public int JpegQuality
    {
        get => _jpegQuality;
        set
        {
            if (SetProperty(ref _jpegQuality, value))
            {
                QueueConfig();
            }
        }
    }

    /// <summary>
    /// Курсор удалённого экрана: вид берётся с сервера, чтобы указатель в области сеанса был
    /// таким же, как на удалённой машине (текстовый над полем ввода, рука над ссылкой и так далее).
    /// </summary>
    public System.Windows.Input.Cursor? RemoteCursor
    {
        get => _remoteCursor;
        private set => SetProperty(ref _remoteCursor, value);
    }

    /// <summary>
    /// Версия сервера, полученная при пинге. Пусто, пока сервер не ответил.
    /// </summary>
    public string ServerVersion
    {
        get => _serverVersion;
        private set => SetProperty(ref _serverVersion, value);
    }

    /// <summary>
    /// Подключение из списка, к которому относится этот сеанс: в него пишется версия сервера.
    /// Может быть <c>null</c> для быстрого просмотра из командной строки.
    /// </summary>
    public SavedConnection? Source { get; init; }

    /// <summary>Что сейчас с каналом — для строки состояния.</summary>
    public string ConfigStatus
    {
        get => _configStatus;
        private set => SetProperty(ref _configStatus, value);
    }

    /// <summary>Клавиатура перехвачена этим сеансом: клавиши уходят на сервер.</summary>
    public bool KeyboardCaptured
    {
        get => _keyboardCaptured;
        private set => SetProperty(ref _keyboardCaptured, value);
    }

    /// <summary>
    /// Передавать ли управляющие действия на сервер. Выключено — сеанс только для просмотра:
    /// мышь и клавиатура не уходят, перехват клавиатуры снимается. Ctrl+Alt+Del остаётся
    /// доступен: это отдельное явное действие, а не «движение мышью».
    /// </summary>
    public bool ControlEnabled
    {
        get => _controlEnabled;
        set
        {
            if (!SetProperty(ref _controlEnabled, value))
            {
                return;
            }

            if (!value)
            {
                ReleaseKeyboard();
            }

            ShowStatus(value
                ? "Управление включено: мышь и клавиатура уходят на сервер."
                : "Управление выключено: сеанс только для просмотра, ввод не передаётся.");
        }
    }

    /// <summary>Показывает сообщение пользователю и придерживает его от служебных обновлений.</summary>
    private void ShowStatus(string message, int holdSeconds = 4)
    {
        Status = message;
        _statusHoldUntilUtc = DateTime.UtcNow.AddSeconds(holdSeconds);
    }

    /// <summary>Включает перехват клавиатуры (фокус на области экрана).</summary>
    public void CaptureKeyboard()
    {
        if (_session is not null && ControlEnabled)
        {
            _keyboard.Enable();
        }
    }

    /// <summary>
    /// Выключает перехват и отпускает нажатое: вызывается при уходе фокуса, смене вкладки,
    /// закрытии сеанса и по комбинации выхода.
    /// </summary>
    public void ReleaseKeyboard() => _keyboard.Disable();

    /// <summary>Сеанс установлен.</summary>
    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                SecureAttentionCommand.Refresh();
            }
        }
    }

    /// <summary>Отправляет Ctrl+Alt+Del на сервер и говорит об этом в строке состояния.</summary>
    public void SendSecureAttention()
    {
        if (_session is null)
        {
            ShowStatus("Сеанс не подключён: Ctrl+Alt+Del отправить некуда.");
            return;
        }

        Send(protocol => protocol.SendSecureAttentionAsync());
        Log.Info("ОТПРАВКА защищённое внимание (Ctrl+Alt+Del на сервере)", nameof(ActiveSession));
        ShowStatus("Отправлено защищённое внимание (Ctrl+Alt+Del на сервере).");
    }

    /// <summary>Подключается и начинает показ экрана.</summary>
    public async Task ConnectAsync(LoginCommand login)
    {
        var (session, error) = await V2ViewSession.ConnectAsync(Host, Port, login, CancellationToken.None);
        if (session is null)
        {
            Status = $"Не подключено: {error}";
            Log.Warn($"Подключение {Host}:{Port}: {error}", nameof(ActiveSession));
            return;
        }

        _session = session;
        _lastLogin = login;
        HookSession(session);
        IsConnected = true;
        Status = "Ожидание кадров…";
        Log.Info($"Подключено к {Host}:{Port} ({login.LoginType.Describe()})", nameof(ActiveSession));

        // Спрашиваем, с чем сервер работает сейчас: ползунки должны показывать правду,
        // а не умолчания формата.
        _ = RequestConfigAsync(session);
    }

    /// <summary>Спрашивает у сервера действующую настройку канала.</summary>
    private async Task RequestConfigAsync(V2ViewSession session)
    {
        try
        {
            await session.RequestConfigAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Настройка канала не запрошена: {ex.Message}", nameof(ActiveSession));
        }
    }

    /// <summary>Ставит настройку канала в очередь на отправку (ползунок двигают — не спешим).</summary>
    private void QueueConfig()
    {
        if (_applyingConfig || _session is null)
        {
            return;
        }

        _configTimer.Stop();
        _configTimer.Start();
    }

    /// <summary>Отправляет накопленную настройку канала на сервер.</summary>
    private void SendChannelConfig()
    {
        _configTimer.Stop();
        var session = _session;
        if (session is null)
        {
            return;
        }

        var changes = new TransferConfig { FrameRate = FrameRate, JpegQuality = JpegQuality };
        _ = SendConfigAsync(session, changes);
    }

    private async Task SendConfigAsync(V2ViewSession session, TransferConfig changes)
    {
        try
        {
            await session.SendConfigAsync(changes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Настройка канала не отправлена: {ex.Message}", nameof(ActiveSession));
        }
    }

    /// <summary>
    /// Сервер сообщил вид курсора: ставим такой же своему указателю в области экрана. Вид
    /// приходит только при изменении, поэтому лишних присвоений нет.
    /// </summary>
    private void OnCursorShapeChanged(CursorType shape)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() =>
        {
            // Сравниваем с null в том числе: первое сообщение обязано примениться, даже если
            // вид совпал с тем, что стоит по умолчанию.
            if (_remoteCursorShape == shape)
            {
                return;
            }

            _remoteCursorShape = shape;
            RemoteCursor = ToCursor(shape);
            Log.Debug($"Курсор удалённого экрана: {shape}", nameof(ActiveSession));
        });
    }

    /// <summary>Вид курсора протокола → системный курсор клиента.</summary>
    private static System.Windows.Input.Cursor ToCursor(CursorType shape) => shape switch
    {
        CursorType.IBeam => System.Windows.Input.Cursors.IBeam,
        CursorType.Wait => System.Windows.Input.Cursors.Wait,
        CursorType.AppStarting => System.Windows.Input.Cursors.AppStarting,
        CursorType.Cross => System.Windows.Input.Cursors.Cross,
        CursorType.UpArrow => System.Windows.Input.Cursors.UpArrow,
        CursorType.SizeNWSE => System.Windows.Input.Cursors.SizeNWSE,
        CursorType.SizeNESW => System.Windows.Input.Cursors.SizeNESW,
        CursorType.SizeWE => System.Windows.Input.Cursors.SizeWE,
        CursorType.SizeNS => System.Windows.Input.Cursors.SizeNS,
        CursorType.SizeAll => System.Windows.Input.Cursors.SizeAll,
        CursorType.No => System.Windows.Input.Cursors.No,
        CursorType.Hand => System.Windows.Input.Cursors.Hand,
        CursorType.Help => System.Windows.Input.Cursors.Help,

        // Стрелка и неизвестный вид: своим курсором приложения сервер с нами пока не делится.
        _ => System.Windows.Input.Cursors.Arrow,
    };

    /// <summary>
    /// Сервер прислал действующую настройку: показываем её значения без повторной отправки —
    /// иначе получился бы бесконечный обмен «клиент поправил, сервер ответил, клиент поправил».
    /// </summary>
    private void OnConfigChanged(TransferConfig values, IReadOnlyList<ConfigRejection> rejected)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() =>
        {
            _applyingConfig = true;
            try
            {
                if (values.FrameRate is { } frameRate)
                {
                    FrameRate = frameRate;
                }

                if (values.JpegQuality is { } quality)
                {
                    JpegQuality = quality;
                }
            }
            finally
            {
                _applyingConfig = false;
            }

            ConfigStatus = rejected.Count == 0
                ? $"Канал: {FrameRate} кадров/с, JPEG {JpegQuality}"
                : $"Канал: {FrameRate} кадров/с, JPEG {JpegQuality}; не принято: " +
                  string.Join(", ", rejected);
        });
    }

    /// <summary>
    /// Отправляет на сервер встроенный пакет обновления. Ход передаётся в строку состояния,
    /// потому что передача занимает время и без отчёта выглядит как зависание.
    /// </summary>
    public async Task<(bool Success, string Message)> UpdateServerAsync()
    {
        var session = _session;
        if (session is null)
        {
            return (false, "сеанс не подключён");
        }

        _timer.Stop();
        try
        {
            var updater = new ServerUpdater(session, progress => Status = progress);
            var result = await updater.SendEmbeddedPackageAsync(CancellationToken.None);
            Status = result.Message;
            return result;
        }
        catch (Exception ex)
        {
            Status = $"Обновление не отправлено: {ex.Message}";
            return (false, ex.Message);
        }
        finally
        {
            _timer.Start();
        }
    }

    /// <summary>Отправляет нажатие или отпускание кнопки мыши по долям 0..65535.</summary>
    public void SendMouseButton(ushort x, ushort y, MouseButtonKind button, MouseButtonAction state)
    {
        if (!ControlEnabled)
        {
            return;
        }

        Log.Info($"ОТПРАВКА мышь: кнопка {button} {state} в {x},{y}", nameof(ActiveSession));

        Send(protocol => protocol.SendMouseButtonAsync(x, y, button, state));
    }

    /// <summary>
    /// Отправляет перемещение указателя. Перемещений в разы больше, чем кликов, поэтому частота
    /// ограничена: чаще раза в 15 мс не отправляем, промежуточные точки отбрасываем — на экране
    /// это не видно, а поток команд не забивается.
    /// </summary>
    public void SendMouseMove(ushort x, ushort y)
    {
        if (!ControlEnabled)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastMoveSentMs < MoveIntervalMs)
        {
            return;
        }

        _lastMoveSentMs = now;
        Send(protocol => protocol.SendMouseMoveAsync(x, y));
    }
    /// <summary>Отправляет прокрутку колеса в точке по долям 0..65535.</summary>
    public void SendMouseWheel(ushort x, ushort y, int delta)
    {
        if (!ControlEnabled)
        {
            return;
        }

        Send(protocol => protocol.SendMouseWheelAsync(x, y, delta));
    }

    private void Send(Func<V2ViewSession, Task> action)
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        // Отправка идёт в фоне: короткий сбой связи не должен подвешивать интерфейс.
        _ = action(session).ContinueWith(
            task => Log.Warn($"Ввод не отправлен: {task.Exception?.GetBaseException().Message}",
                nameof(ActiveSession)),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void OnScreenChanged(VideoScreenInfoCommand screen)
    {
        var window = System.Windows.Application.Current?.Dispatcher;
        if (window is null)
        {
            return;
        }

        window.BeginInvoke(() =>
        {
            // Битмап здесь НЕ создаём: новый WriteableBitmap пуст, и подмена источника
            // показывала чёрный экран, пока в него не запишут первый кадр. Новый размер
            // заметит отрисовка и подменит источник вместе с содержимым.
            Status = screen.DesktopKind switch
            {
                // Оператор должен понимать, что видит не рабочий стол пользователя, а системный
                // экран: там ввод идёт в окна, которые обычно скрыты (UAC, вход в систему).
                DesktopKind.SecureUac =>
                    $"Защищённый рабочий стол (UAC): {screen.ImageWidth}×{screen.ImageHeight}",
                DesktopKind.LogonScreen =>
                    $"Экран входа в систему: {screen.ImageWidth}×{screen.ImageHeight}",
                _ => $"Экран {screen.SourceWidth}×{screen.SourceHeight} → " +
                     $"{screen.ImageWidth}×{screen.ImageHeight}, «{screen.DesktopName}»",
            };
        });
    }

    private void OnClosed(string reason)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() =>
        {
            IsConnected = false;

            // Выход пользователя на сервере убивает процесс сервера экрана вместе с сеансом:
            // связь рвётся, а картинка остаётся замершей. Вместо «сеанс завершён» пробуем
            // переподключиться сами — сервер поднимется в том же сеансе на экране входа.
            var reconnect = !_closing && _lastLogin is not null && _reconnectAttempts < MaxReconnectAttempts;
            Status = reconnect
                ? $"Соединение разорвано: {reason}. Переподключаюсь…"
                : $"Сеанс завершён: {reason}";

            if (reconnect)
            {
                _ = ReconnectAsync(reason);
            }
        });
    }

    /// <summary>
    /// Подписка на события сеанса — одна точка для первичного подключения и переподключения.
    /// </summary>
    /// <remarks>
    /// Раньше подписки были расставлены по веткам, и версия сервера подписывалась только в
    /// переподключении: при обычном подключении она не появлялась никогда.
    /// </remarks>
    private void HookSession(V2ViewSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        session.ScreenChanged += OnScreenChanged;
        session.Closed += OnClosed;
        session.ConfigChanged += OnConfigChanged;
        session.CursorShapeChanged += OnCursorShapeChanged;

        // Версия сервера приходит вместе с ответом на пинг: кладём её в подключение, чтобы
        // интерфейс показывал живую версию. Поле системное, в файл подключений не сохраняется.
        session.ServerVersionReceived += version =>
        {
            if (ServerVersion == version)
            {
                return;
            }

            ServerVersion = version;
            if (Source is not null)
            {
                Source.ServerVersion = version;
            }

            Log.Info($"Версия сервера (из Pong): {version}", nameof(ActiveSession));
        };
    }

    /// <summary>
    /// Переподключение после неожиданного разрыва (например, выход пользователя на сервере).
    /// </summary>
    private async Task ReconnectAsync(string reason)
    {
        // Только одна цепочка попыток. Без этого каждое закрытие сеанса запускало свою цепочку,
        // они наперегонки открывали соединения, сервер рвал их пачками, и получалась лавина
        // подключений и «Видеопоток завершён: кадров 0» в журнале.
        if (_reconnecting)
        {
            return;
        }

        if (_closing || _lastLogin is null || _reconnectAttempts >= MaxReconnectAttempts)
        {
            return;
        }

        _reconnecting = true;
        try
        {
            await ReconnectCoreAsync(reason).ConfigureAwait(true);
        }
        finally
        {
            _reconnecting = false;
        }
    }

    private async Task ReconnectCoreAsync(string reason)
    {
        _reconnectAttempts++;
        ShowStatus($"Переподключаюсь (попытка {_reconnectAttempts} из {MaxReconnectAttempts})…", 8);

        // Пауза растёт: серверу нужно время подняться в сеансе после выхода пользователя.
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * _reconnectAttempts, 10))).ConfigureAwait(true);
        if (_closing)
        {
            return;
        }

        var login = _lastLogin!;
        var (session, error) = await V2ViewSession.ConnectAsync(Host, Port, login,
            CancellationToken.None).ConfigureAwait(true);
        if (session is null || error is not null)
        {
            ShowStatus($"Переподключиться не удалось: {error}", 8);
            _reconnecting = false;
            _ = ReconnectAsync(reason);
            return;
        }

        var previous = _session;
        _session = session;
        HookSession(session);
        if (previous is not null)
        {
            await previous.DisposeAsync().ConfigureAwait(true);
        }

        _reconnectAttempts = 0;
        IsConnected = true;
        ShowStatus("Соединение восстановлено.", 5);
        Log.Info("Соединение восстановлено после разрыва", nameof(ActiveSession));
    }

    private void Render()
    {
        try
        {
            RenderCore();
        }
        catch (Exception ex)
        {
            _timer.Stop();
            Status = $"Отрисовка остановлена: {ex.GetType().Name}: {ex.Message}";
            Log.Warn($"Отрисовка кадра: {ex.Message}", nameof(ActiveSession));
        }
    }

    private void RenderCore()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        var receiver = session.Receiver;

        // Сторож потока видео. Сервер не присылает кадр, если картинка не изменилась, поэтому
        // «нет новых кадров» ещё не беда. Но если их нет долго, а картинка при этом застыла
        // (потеря синхронизации, сбой захвата на защищённом столе), просим опорный кадр —
        // сервер это умеет, а клиент раньше никогда не просил, и замирание оставалось навсегда.
        if (receiver.Version != _lastSeenVersion)
        {
            _lastSeenVersion = receiver.Version;
            _lastFrameUtc = DateTime.UtcNow;
            _stallReported = false;
        }
        else if (IsConnected && DateTime.UtcNow - _lastFrameUtc > TimeSpan.FromSeconds(8) &&
                 DateTime.UtcNow >= _nextKeyframeRequestUtc)
        {
            _nextKeyframeRequestUtc = DateTime.UtcNow.AddSeconds(8);
            _ = session.RequestKeyframeAsync(CancellationToken.None);
            if (!_stallReported)
            {
                _stallReported = true;
                ShowStatus($"Нет новых кадров {(int)(DateTime.UtcNow - _lastFrameUtc).TotalSeconds} с — " +
                           "запросил опорный кадр");
                Log.Info("Поток видео замер — запрошен опорный кадр", nameof(ActiveSession));
            }
        }

        if (receiver.Width == 0 || receiver.Height == 0)
        {
            return;
        }

        // Пустой буфер не показываем вовсе: после смены размера экрана в нём ещё нет картинки,
        // и запись такого буфера выглядела как чёрный кадр. Ждём первый тайл.
        if (!receiver.HasContent)
        {
            return;
        }

        var bitmap = _bitmap;
        if (bitmap is null || bitmap.PixelWidth != receiver.Width || bitmap.PixelHeight != receiver.Height)
        {
            // Новый размер: создаём битмап и сразу наполняем его содержимым, и только потом
            // подменяем источник — так на экране не бывает пустого кадра.
            bitmap = new WriteableBitmap(receiver.Width, receiver.Height, 96, 96, PixelFormats.Bgra32, null);
            _bitmap = bitmap;
            bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, receiver.Width, receiver.Height),
                receiver.RawBuffer, receiver.Stride, 0);
            Image = bitmap;
            _shownVersion = receiver.Version;
            _framesShown++;
            return;
        }

        if (receiver.Version == _shownVersion)
        {
            return;
        }

        var buffer = receiver.RawBuffer;
        if (buffer.Length < receiver.Stride * receiver.Height)
        {
            return;
        }

        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, receiver.Width, receiver.Height), buffer,
            receiver.Stride, 0);
        _shownVersion = receiver.Version;
        _framesShown++;

        if (_framesShown % 30 == 0 && DateTime.UtcNow >= _statusHoldUntilUtc)
        {
            Status = $"Кадров {_framesShown}, тайлов применено {receiver.TilesApplied}, " +
                     $"отброшено {receiver.TilesDropped}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        _timer.Stop();
        _configTimer.Stop();
        _keyboard.Dispose();
        if (_session is null)
        {
            return;
        }

        var session = _session;
        _session = null;
        session.ScreenChanged -= OnScreenChanged;
        session.Closed -= OnClosed;
        session.ConfigChanged -= OnConfigChanged;
        session.CursorShapeChanged -= OnCursorShapeChanged;
        await session.DisposeAsync();
        IsConnected = false;
    }
}
