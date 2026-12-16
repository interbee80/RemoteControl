using RemoteControl.Core.Video;
using RemoteControl.Core.Protocol.V2.Commands;
using RemoteControl.Core.Update;
using RemoteControl.Core.Update.V2;
using RemoteControl.Core.Util;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Protocols;
using RemoteControl.Core.Protocol.V2.Sessions;
using RemoteControl.Core.Video.V2;

namespace RemoteControl.Server.V2;

/// <summary>
/// Одно соединение v2: вход на управляющем, привязка потока видео и запуск передачи экрана.
/// </summary>
/// <remarks>
/// Роль соединения определяется первой командой: <c>LoginRequest</c> — управляющее,
/// <c>Bind</c> — соединение данных. До входа и до привязки посторонние команды не
/// исполняются — то же правило, что описано для протокола, только проверяется здесь явно,
/// потому что роль заранее неизвестна.
/// </remarks>
public sealed class V2ScreenSession : IAsyncDisposable
{
    private readonly ServerCommandProtocol _protocol;
    private readonly SessionTokenRegistry _tokens;
    private readonly string _passwordHash;
    private readonly int _defaultFrameRate;
    private readonly VideoEncoderSettings _defaultSettings;
    private readonly CancellationTokenSource _cts;
    private readonly string _address;

    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SessionTicket? _ticket;
    private readonly InputInjector _injector = new();
    private ScreenVideoSource? _source;
    private ScreenStreamPump? _pump;
    private Task? _pumpTask;
    /// <summary>Действующая настройка канала: с ней сервер работает и о ней сообщает клиенту.</summary>
    private TransferConfig _config;
    private readonly HashSet<PressedKey> _pressedKeys = [];

    /// <summary>Координатор обновления — общий на сервер, сеанс только говорит от своего имени.</summary>
    private readonly UpdateCoordinator? _updates;

    /// <summary>Чем ставить принятый пакет; <c>null</c> — режим без установки (просмотр экрана).</summary>
    private readonly IServerUpdateInstaller? _installer;

    /// <summary>Останавливает сервер после запуска установки: процесс обязан завершиться сам.</summary>
    private readonly Action? _stopAfterUpdate;

    /// <summary>Ограничение перебора учётных данных — общее на сервер, а не на соединение.</summary>
    private readonly Core.Security.LoginThrottle? _throttle;

    /// <summary>Разрешено ли показывать защищённый рабочий стол (UAC, экран входа).</summary>
    private readonly bool _allowSecureDesktop;

    /// <summary>
    /// Канал к серверу экрана в сеансе. Если он есть, служба держит протокол и пересылает команды,
    /// а захват и ввод выполняет сеанс; если нет — работает по-старому, в одном процессе.
    /// </summary>
    private readonly WorkerLinkHub? _worker;

    /// <summary>Как сеанс называется в координаторе обновления.</summary>
    private readonly string _ownerId;

    /// <summary>Простой, после которого сеанс закрывается (клавиши при этом отпускаются).</summary>
    private const int IdleTimeoutSeconds = 30;

    /// <summary>Поток привязан: повторная привязка на этом соединении запрещена.</summary>
    private bool _bound;

    public V2ScreenSession(Stream stream, SessionTokenRegistry tokens, string passwordHash, string address,
        VideoEncoderSettings? settings = null, int frameRate = 15, UpdateCoordinator? updates = null,
        IServerUpdateInstaller? installer = null, Action? stopAfterUpdate = null,
        Core.Security.LoginThrottle? throttle = null, CancellationToken serverToken = default,
        bool allowSecureDesktop = true, WorkerLinkHub? worker = null)
    {
        _protocol = new ServerCommandProtocol();
        _tokens = tokens;
        _passwordHash = passwordHash;
        _address = address;
        _defaultSettings = settings ?? new VideoEncoderSettings { KeyFrameIntervalMs = 2000 };
        _defaultFrameRate = frameRate;

        // Настройка канала начинается с того, с чем сервер действительно работает: иначе
        // клиент, спросив состояние, увидел бы умолчания формата, а не свои настройки.
        _config = new TransferConfig
        {
            FrameRate = Math.Clamp(_defaultFrameRate, TransferConfig.MinFrameRate, TransferConfig.MaxFrameRate),
            JpegQuality = _defaultSettings.JpegQuality,
            ScalePercent = 100,
            CursorRate = 10,
            CursorEnabled = true,
            TileSize = _defaultSettings.TileSize,
            OnlyChangedRegions = _defaultSettings.OnlyChangedRegions,
            KeyFrameIntervalMs = _defaultSettings.KeyFrameIntervalMs,
            TargetKbps = 8000,
            ColorBits = _defaultSettings.ColorBits,
        };
        _updates = updates;
        _installer = installer;
        _stopAfterUpdate = stopAfterUpdate;
        _throttle = throttle;
        _allowSecureDesktop = allowSecureDesktop;
        _worker = worker;
        _ownerId = address;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);

        // Подписка строго до запуска приёма. Клиент отправляет вход сразу после рукопожатия,
        // и команда, попавшая в окно между Init и подпиской, раньше пропадала: сервер молчал,
        // а повторное подключение к тому же серверу заканчивалось «сервер не ответил на вход».
        _protocol.Recv += OnCommand;
        _protocol.Closed += (_, reason) => OnClosed(reason);
        _protocol.Init(stream, _cts.Token).GetAwaiter().GetResult();

        _ = WatchIdleAsync();
    }

    /// <summary>Адрес клиента — для журнала.</summary>
    public string Address => _address;

    /// <summary>Завершается, когда соединение закрыто.</summary>
    public Task Completion => _completion.Task;

    private void OnCommand(CommandType type, byte[] data)
    {
        // Признак живого клиента ведёт сам протокол (время приёма обновляется и для служебных
        // команд, которые до обработчика не доходят): по нему работает сторож простоя.

        // Обработчик вызывается из цикла приёма: тяжёлое — в отдельную задачу, чтобы не
        // задерживать чтение следующих команд.
        _ = HandleAsync(type, data);
    }

    private async Task HandleAsync(CommandType type, byte[] data)
    {
        try
        {
            switch (type)
            {
                case CommandType.LoginRequest:
                    await HandleLoginAsync(data).ConfigureAwait(false);
                    break;

                case CommandType.Bind:
                    await HandleBindAsync(data).ConfigureAwait(false);
                    break;

                case CommandType.ConfigSet:
                    await HandleConfigAsync(data).ConfigureAwait(false);
                    await ForwardToWorkerAsync(type, data).ConfigureAwait(false);
                    break;

                case CommandType.VideoKeyframeRequest:
                    // В режиме просмотра опорный кадр отправляется по смене геометрии;
                    // отдельный запрос просто игнорируем, поток идёт дальше.
                    Log.Debug($"[{_address}] запрос опорного кадра (режим просмотра)", nameof(V2ScreenSession));
                    break;

                case CommandType.MouseMove:
                case CommandType.Key:
                case CommandType.SecureAttention:
                case CommandType.MouseButton:
                case CommandType.MouseWheel:
                    // Ввод внедряет только сеанс: у службы нет рабочего стола. Команда уходит
                    // по каналу как есть — тем же типом и теми же байтами, что прислал клиент.
                    if (await ForwardToWorkerAsync(type, data).ConfigureAwait(false))
                    {
                        break;
                    }

                    switch (type)
                    {
                        case CommandType.MouseMove:
                            HandleMouseMove(data);
                            break;
                        case CommandType.Key:
                            HandleKey(data);
                            break;
                        case CommandType.SecureAttention:
                            HandleSecureAttention();
                            break;
                        case CommandType.MouseButton:
                            HandleMouseButton(data);
                            break;
                        case CommandType.MouseWheel:
                            HandleMouseWheel(data);
                            break;
                    }

                    break;

                case CommandType.UpdateOffer:
                    await HandleUpdateOfferAsync(data).ConfigureAwait(false);
                    break;

                case CommandType.UpdateChunk:
                    await HandleUpdateChunkAsync(data).ConfigureAwait(false);
                    break;

                case CommandType.UpdateCommit:
                    await HandleUpdateCommitAsync(data).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[{_address}] обработка {type}: {ex.GetType().Name}: {ex.Message}", nameof(V2ScreenSession));
        }
    }

    /// <summary>Заявка на обновление: сервер решает, брать ли пакет, и отвечает решением.</summary>
    private async Task HandleUpdateOfferAsync(byte[] data)
    {
        // Что обновление доступно только вошедшему оператору, теперь проверяет протокол
        // (ServerCommandProtocol): до авторизации команда сюда не доходит вовсе.

        // Отказ до передачи: незачем гонять сотни килобайт туда, где пакет всё равно
        // не поставят — приём обновлений выключен или установки за спиной нет.
        if (_updates is null || _installer is null)
        {
            await SendDecisionAsync(UpdateStatus.Denied, 0,
                _updates is null
                    ? "обновление не включено на этом сервере"
                    : "обновление не применяется: сервер запущен без установки (режим просмотра)").ConfigureAwait(false);
            return;
        }

        if (!BaseCommandData.TryDecode<UpdateOfferCommand>(data, out var command, out var error) ||
            command is null)
        {
            await SendDecisionAsync(UpdateStatus.Denied, 0, $"заявка не разобрана: {error}")
                .ConfigureAwait(false);
            return;
        }

        var status = _updates.Offer(_ownerId, command.Version, command.TotalSize, command.Sha256,
            command.Name, BuildVersion.Current, out var ticket, out var reason);
        var transferId = ticket?.Id ?? 0;

        Log.Info($"[{_address}] обновление: заявка {command.Version} ({command.TotalSize / 1024} КБ) — " +
                 $"{status}{(reason.Length > 0 ? ": " + reason : string.Empty)}", nameof(V2ScreenSession));

        await SendDecisionAsync(status, transferId,
            status == UpdateStatus.Accepted ? string.Empty : reason).ConfigureAwait(false);
    }

    /// <summary>Кусок пакета: принимается по порядку, ответ не ждёт.</summary>
    private async Task HandleUpdateChunkAsync(byte[] data)
    {
        if (_updates is null)
        {
            return;
        }

        if (!BaseCommandData.TryDecode<UpdateChunkCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] кусок обновления не разобран: {error}", nameof(V2ScreenSession));
            return;
        }

        var status = _updates.AppendChunk(command.TransferId, command.Offset, command.Data);
        if (status == UpdateStatus.Accepted)
        {
            return;
        }

        // Отказ посреди передачи: сообщаем и отпускаем передачу, клиент начнёт заново.
        _updates.Abort(command.TransferId, status);
        Log.Warn($"[{_address}] обновление остановлено: {status}", nameof(V2ScreenSession));
        await SendResultAsync(command.TransferId, status, BuildVersion.Current, status.ToString())
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Пакет собран целиком: проверяем сумму, запускаем установку и сообщаем клиенту итог.
    /// </summary>
    /// <remarks>
    /// После успешного запуска установки сервер обязан завершиться: применяющий процесс
    /// ждёт именно этого и только потом заменяет файлы программы. Служба поднимет сервер
    /// заново уже на новой версии.
    /// </remarks>
    private async Task HandleUpdateCommitAsync(byte[] data)
    {
        if (_updates is null)
        {
            return;
        }

        if (!BaseCommandData.TryDecode<UpdateCommitCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] подтверждение обновления не разобрано: {error}",
                nameof(V2ScreenSession));
            return;
        }


        // Commit отвечает «принят» и переводит обновление в состояние «применяется»: пакет
        // проверен по сумме, и с этого момента его ставят, а не досылают.
        var status = _updates.Commit(command.TransferId, out var ticket, out var reason);
        var version = ticket?.Version ?? BuildVersion.Current;
        var stopAfterReply = false;

        if (status == UpdateStatus.Accepted && ticket is not null)
        {
            var installedVersion = string.Empty;
            var installError = string.Empty;
            var started = _installer is not null &&
                          _installer.TryStart(ticket, out installedVersion, out installError);

            if (started)
            {
                version = installedVersion;
                stopAfterReply = true;

                // Клиенту — «применяется»: это правда, установка запущена, сервер перезапустится.
                status = UpdateStatus.Applying;
                Log.Info($"[{_address}] обновление {version} принято, установка запущена",
                    nameof(V2ScreenSession));
            }
            else
            {
                // Применять не удалось: передачу освобождаем, иначе сервер навсегда остался бы
                // «занятым» пакетом, который никто не поставит.
                _updates.Abort(ticket.Id, UpdateStatus.Failed);
                status = UpdateStatus.Failed;
                reason = _installer is null
                    ? "обновление не применяется: сервер запущен без установки (режим просмотра)"
                    : installError;
                Log.Error($"[{_address}] обновление {version} не применено: {reason}",
                    nameof(V2ScreenSession));
            }
        }
        else
        {
            Log.Warn($"[{_address}] обновление не применено: {status} {reason}", nameof(V2ScreenSession));
        }

        await SendResultAsync(command.TransferId, status, version, reason).ConfigureAwait(false);

        if (stopAfterReply)
        {
            Log.Info($"[{_address}] сервер останавливается для установки {version}",
                nameof(V2ScreenSession));
            _stopAfterUpdate?.Invoke();
        }
    }

    private Task SendDecisionAsync(UpdateStatus status, int transferId, string reason)
        => _protocol.Send(new UpdateDecisionCommand(status, transferId, reason), _cts.Token);

    private Task SendResultAsync(int transferId, UpdateStatus status, string version, string reason)
        => _protocol.Send(new UpdateResultCommand(transferId, status, version, reason), _cts.Token);
    /// <summary>Перемещение указателя: одна запись, без кнопок.</summary>
    private void HandleMouseMove(byte[] data)
    {
        if (!BaseCommandData.TryDecode<MouseMoveCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] перемещение не разобрано: {error}", nameof(V2ScreenSession));
            return;
        }

        Inject([InputRecord.MouseMove(command.X, command.Y, Environment.TickCount)], "курсор");
    }

    /// <summary>
    /// Нажатие или отпускание клавиши. Сервер делает ровно то, что сказали: повторный Down не
    /// отсеивается, Up без Down тоже уходит. Реестр нужен только для уборки при разрыве — это
    /// множество, поэтому сто Down и один Up дают одну запись и один отпуск.
    /// </summary>
    private void HandleKey(byte[] data)
    {
        if (!BaseCommandData.TryDecode<KeyCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] клавиша не разобрана: {error}", nameof(V2ScreenSession));
            return;
        }

        // Обобщаем коды сторон: SendInput ждёт VK_SHIFT/VK_CONTROL/VK_MENU, а сторона клавиши
        // передаётся скан-кодом. Клиент это уже делает, но старый клиент может прислать 0xA0…0xA5.
        var normalizedVirtualKey = command.VirtualKey switch
        {
            0xA0 or 0xA1 => (ushort)0x10,
            0xA2 or 0xA3 => (ushort)0x11,
            0xA4 or 0xA5 => (ushort)0x12,
            _ => command.VirtualKey,
        };

        // Полный лог приёма: по нему видно, что дошло до сервера — включая системные клавиши
        // и символ, посчитанный клиентом. Формат совпадает с клиентским «ОТПРАВКА ключ: …»,
        // поэтому две строки рядом сравниваются построчно.
        Log.Info($"[{_address}] ПРИЁМ ключ: vk=0x{normalizedVirtualKey:X2} scan=0x{command.ScanCode:X2} " +
                 $"{command.Action}{(command.Extended ? " extended" : string.Empty)}" +
                 $"{(command.System ? " system" : string.Empty)}" +
                 $"{(command.TextChar > 0 ? $" символ «{(char)command.TextChar}»" : string.Empty)}" +
                 $" (получено vk=0x{command.VirtualKey:X2})",
            nameof(V2ScreenSession));

        var key = new PressedKey(normalizedVirtualKey, command.ScanCode, command.Extended, command.System,
            command.TextChar);
        if (command.Action == KeyAction.Down)
        {
            _pressedKeys.Add(key);
        }
        else
        {
            _pressedKeys.Remove(key);
        }

        InjectKey(key, command.Action == KeyAction.Down);
    }

    /// <summary>Защищённое внимание: Ctrl+Alt+Del, только через SendSAS.</summary>
    private void HandleSecureAttention()
    {
        Log.Info($"[{_address}] ПРИЁМ защищённое внимание (Ctrl+Alt+Del)", nameof(V2ScreenSession));
        if (!_injector.SendSecureAttention(out var error))
        {
            Log.Warn($"[{_address}] защищённое внимание не отправлено: {error}", nameof(V2ScreenSession));
            return;
        }

        Log.Info($"[{_address}] защищённое внимание отправлено", nameof(V2ScreenSession));
    }

    /// <summary>Внедряет одно нажатие или отпускание клавиши.</summary>
    private void InjectKey(PressedKey key, bool down)
    {
        var info = ScreenInfoProvider.Query(captureAllMonitors: true);
        var sourceRect = ScreenInfoProvider.CaptureRectangle(info);
        var record = InputRecord.Key(down ? InputKind.KeyDown : InputKind.KeyUp, key.VirtualKey,
            key.ScanCode, key.Extended, key.System, Environment.TickCount, key.TextChar);

        if (!_injector.Inject([record], sourceRect, out var error))
        {
            Log.Warn($"[{_address}] ИНЖЕКТ ключ: не доставлено ({_injector.LastPath}): {error}",
                nameof(V2ScreenSession));
            return;
        }

        Log.Info($"[{_address}] ИНЖЕКТ ключ: доставлено путём «{_injector.LastPath}»",
            nameof(V2ScreenSession));
    }

    /// <summary>
    /// Отпускает всё, что осталось нажатым в этом сеансе: без этого клавиша, зажатая в момент
    /// разрыва, осталась бы нажатой на машине. Множество — значит один отпуск на клавишу,
    /// сколько бы Down ни пришло.
    /// </summary>
    private void ReleasePressedKeys()
    {
        if (_pressedKeys.Count == 0)
        {
            return;
        }

        var info = ScreenInfoProvider.Query(captureAllMonitors: true);
        var sourceRect = ScreenInfoProvider.CaptureRectangle(info);
        var released = 0;

        foreach (var key in _pressedKeys)
        {
            var record = InputRecord.Key(InputKind.KeyUp, key.VirtualKey, key.ScanCode, key.Extended,
                key.System, Environment.TickCount);
            if (_injector.Inject([record], sourceRect, out _))
            {
                released++;
            }
        }

        Log.Info($"[{_address}] отпущено клавиш при закрытии: {released} из {_pressedKeys.Count}",
            nameof(V2ScreenSession));
        _pressedKeys.Clear();
    }

    /// <summary>
    /// Сторож простоя: нет команд дольше <see cref="IdleTimeoutSeconds"/> — сеанс закрывается
    /// принудительно, что приводит к Dispose и отпусканию клавиш. Живой клиент присылает Ping.
    /// </summary>
    private async Task WatchIdleAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Живой поток кадров тоже признак жизни: клиент может не успевать слать пинг
            // (например, заблокирован отрисовкой), но видео при этом идёт — рвать сеанс нельзя.
            var framesRecent = _pump is not null && _pump.LastFrameSentUtc is { } sent &&
                               DateTime.UtcNow - sent <= TimeSpan.FromSeconds(IdleTimeoutSeconds);
            if (framesRecent ||
                DateTime.UtcNow - _protocol.LastReceivedUtc <= TimeSpan.FromSeconds(IdleTimeoutSeconds))
            {
                continue;
            }

            Log.Warn($"[{_address}] команд нет дольше {IdleTimeoutSeconds} с — закрываю сеанс",
                nameof(V2ScreenSession));
            _protocol.Close();
            return;
        }
    }
    /// <summary>
    /// Нажатие или отпускание кнопки мыши. Координаты приходят в долях 0..65535 — ровно в том
    /// виде, в каком их ждёт инжектор, поэтому пересчитывать ничего не нужно: он сам
    /// разворачивает долю по прямоугольнику виртуального стола (с учётом отрицательных начал).
    /// </summary>
    private void HandleMouseButton(byte[] data)
    {
        // Разбор по описанию полей самой команды: раскладка живёт в одном месте.
        if (!BaseCommandData.TryDecode<MouseButtonCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] кнопка мыши не разобрана: {error}", nameof(V2ScreenSession));
            return;
        }

        var button = command.Button;
        var down = command.Action == MouseButtonAction.Down;
        var x = command.X;
        var y = command.Y;
        var timestamp = Environment.TickCount;

        // Кнопка в SendInput координат не несёт: запись с LEFT/RIGHTDOWN не двигает курсор,
        // клик случился бы там, где он стоял. Поэтому сначала перемещение в точку, затем кнопка —
        // двумя записями одного вызова, чтобы курсор не успел уехать между ними.
        var records = new List<InputRecord>
        {
            InputRecord.MouseMove(x, y, timestamp),
            InputRecord.MouseButton(ToInjectorButton(button), down, x, y, timestamp),
        };
        Inject(records, $"{button} {(down ? "вниз" : "вверх")}");
    }

    /// <summary>Прокрутка колеса в точке: 120 — один щелчок, положительная величина — от себя.</summary>
    private void HandleMouseWheel(byte[] data)
    {
        if (!BaseCommandData.TryDecode<MouseWheelCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"[{_address}] колесо не разобрано: {error}", nameof(V2ScreenSession));
            return;
        }

        var x = command.X;
        var y = command.Y;
        var delta = command.Delta;

        var records = new List<InputRecord>
        {
            InputRecord.MouseWheel((short)Math.Clamp(delta, short.MinValue, short.MaxValue), false, x, y,
                Environment.TickCount),
        };
        Inject(records, $"колесо {delta}");
    }

    /// <summary>Внедряет записи ввода в прямоугольник виртуального стола.</summary>
    private void Inject(List<InputRecord> records, string what)
    {
        var info = ScreenInfoProvider.Query(captureAllMonitors: true);
        var sourceRect = ScreenInfoProvider.CaptureRectangle(info);
        if (!_injector.Inject(records, sourceRect, out var error))
        {
            Log.Warn($"[{_address}] ввод не внедрён ({what}): {error}", nameof(V2ScreenSession));
        }
        else
        {
            Log.Debug($"[{_address}] ввод: {what}", nameof(V2ScreenSession));
        }
    }

    /// <summary>Кнопка нового протокола → номер кнопки, который понимает инжектор.</summary>
    private static int ToInjectorButton(MouseButtonKind button) => button switch
    {
        MouseButtonKind.Left => 0,
        MouseButtonKind.Right => 1,
        MouseButtonKind.Middle => 2,
        MouseButtonKind.XButton1 => 3,
        _ => 4,
    };
    /// <summary>
    /// Вход: три способа — пароль сервера, файл-ключ и учётная запись ПК. Проверка каждого
    /// сводится к тем же помощникам, что и в старом протоколе, поэтому политика одна.
    /// </summary>
    private async Task HandleLoginAsync(byte[] data)
    {
        if (!BaseCommandData.TryDecode<LoginCommand>(data, out var command, out var error) || command is null)
        {
            await RejectLoginAsync(LoginStatus.BadRequest, error ?? "данные входа не разобраны").ConfigureAwait(false);
            return;
        }

        // Перебор считаем по адресу клиента: блокируем адрес, а не весь сервер.
        var lockKey = _address;
        if (_throttle is not null && _throttle.RemainingLockout(lockKey) is { } left)
        {
            await RejectLoginAsync(LoginStatus.LockedOut,
                $"слишком много неудачных попыток: вход закрыт ещё на {Math.Ceiling(left.TotalSeconds)} с")
                .ConfigureAwait(false);
            return;
        }

        var (ok, displayName, reject) = VerifyLogin(command);
        if (!ok)
        {
            var lockedNow = _throttle?.RegisterFailure(lockKey) == true;
            await RejectLoginAsync(lockedNow ? LoginStatus.LockedOut : LoginStatus.BadCredentials, reject)
                .ConfigureAwait(false);
            return;
        }

        _throttle?.Reset(lockKey);
        _ticket = _tokens.Issue($"v2-{_address}");

        // Сначала результат, потом авторизация: LoginResult разрешён только до входа, а после
        // открытия набора команд управляющего соединения он уже не пройдёт политику протокола.
        await _protocol.Send(new LoginResultCommand(LoginStatus.Ok, null, _ticket.Token), _cts.Token)
            .ConfigureAwait(false);
        _protocol.AuthorizeControl();
        Log.Info($"[{_address}] вход выполнен ({displayName}), токен выдан", nameof(V2ScreenSession));
    }

    /// <summary>Проверяет данные входа выбранным способом. Возвращает признак, кто вошёл и причину отказа.</summary>
    private (bool Ok, string Who, string Reject) VerifyLogin(LoginCommand command) => command.LoginType switch
    {
        LoginType.ServerPassword => Core.Security.PasswordHasher.Verify(command.Password, _passwordHash)
            ? (true, "по паролю сервера", string.Empty)
            : (false, string.Empty, "неверный пароль сервера"),

        LoginType.KeyFile => VerifyKeyFile(command.KeyBytes),

        LoginType.WindowsAccount => Core.Security.WindowsAccountAuth
            .TryAuthenticateAdmin(command.UserName, command.Password, out var displayName, out var accountError)
            ? (true, $"по учётной записи {displayName}", string.Empty)
            : (false, string.Empty, accountError),

        _ => (false, string.Empty, $"способ входа {command.LoginType} не поддерживается"),
    };

    /// <summary>Файл-ключ: байты должны совпасть с одним из ключей в каталоге данных сервера.</summary>
    private static (bool Ok, string Who, string Reject) VerifyKeyFile(byte[] keyBytes)
    {
        if (keyBytes.Length == 0)
        {
            return (false, string.Empty, "файл-ключ не передан");
        }

        if (!Core.Security.KeyFileStore.IsAcceptableSize(keyBytes.Length))
        {
            return (false, string.Empty,
                $"размер файла-ключа {keyBytes.Length} байт вне пределов " +
                $"{Core.Security.KeyFileStore.MinBytes}…{Core.Security.KeyFileStore.MaxBytes}");
        }

        var keys = new Core.Security.KeyFileStore(RcPaths.ServerKeysDirectory);
        return keys.TryMatch(keyBytes, out var fileName)
            ? (true, $"по файлу-ключу «{fileName}»", string.Empty)
            : (false, string.Empty, "файл-ключ не найден на сервере");
    }

    private async Task RejectLoginAsync(LoginStatus status, string reason)
    {
        await _protocol.Send(new LoginResultCommand(status, reason), _cts.Token).ConfigureAwait(false);
        Log.Warn($"[{_address}] вход отклонён: {status} — {reason}", nameof(V2ScreenSession));
        await Task.Delay(200).ConfigureAwait(false);
        _protocol.Close();
    }

    private async Task HandleBindAsync(byte[] data)
    {
        if (!BaseCommandData.TryDecode<BindCommand>(data, out var command, out var error) || command is null)
        {
            await _protocol.Send(new BindOkCommand(BindStatus.BadToken, error ?? "привязка не разобрана"),
                _cts.Token).ConfigureAwait(false);
            return;
        }

        if (_bound)
        {
            await _protocol.Send(new BindOkCommand(BindStatus.AlreadyBound,
                "поток уже привязан на этом соединении"), _cts.Token).ConfigureAwait(false);
            return;
        }

        if (command.StreamKind != DataStreamKind.Video)
        {
            await _protocol.Send(new BindOkCommand(BindStatus.UnknownStream,
                $"в режиме просмотра доступен только поток видео, пришло {command.StreamKind}"),
                _cts.Token).ConfigureAwait(false);
            return;
        }

        if (!_tokens.TryBind(command.Token, command.StreamKind, out var ticket, out var status) || ticket is null)
        {
            await _protocol.Send(new BindOkCommand(status, "токен не принят"), _cts.Token).ConfigureAwait(false);
            Log.Warn($"[{_address}] привязка отклонена: {status}", nameof(V2ScreenSession));
            return;
        }

        _bound = true;

        // Тот же порядок, что и со входом: итог привязки уходит до авторизации — после неё
        // BindOk на этом соединении уже не разрешён.
        await _protocol.Send(new BindOkCommand(BindStatus.Ok), _cts.Token).ConfigureAwait(false);
        _protocol.AuthorizeData(DataStreamKind.Video);
        Log.Info($"[{_address}] видео привязано, начинаю передачу экрана", nameof(V2ScreenSession));

        if (_worker is not null)
        {
            // Кадры приходят из сеанса по каналу. Подписка после BindOk: до привязки видео
            // отправлять некуда, а команда, пришедшая раньше, просто останется в канале.
            _worker.Received += ForwardFromWorker;
            if (!_worker.IsConnected)
            {
                Log.Warn($"[{_address}] сеанс ещё не подключён — кадры начнутся после подключения",
                    nameof(V2ScreenSession));
            }

            return;
        }

        _source = new ScreenVideoSource(allowSecureDesktop: _allowSecureDesktop);
        _pump = new ScreenStreamPump(_protocol, _source, _defaultSettings, _defaultFrameRate);

        // Курсор клиенту нужен отдельными командами: в картинку он не впечатывается, поэтому
        // без них указатель остаётся стрелкой, какой бы вид ни был у курсора на сервере.
        _pump.ApplyCursorSettings(_config.CursorEnabled ?? true, _config.CursorRate ?? 10);

        _pumpTask = Task.Run(() => _pump.RunAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>
    /// Пересылает команду в сеанс. Возвращает <c>true</c>, если канал есть и отправка удалась —
    /// тогда служба сама команду не обрабатывает.
    /// </summary>
    private async Task<bool> ForwardToWorkerAsync(CommandType type, byte[] data)
    {
        if (_worker is null)
        {
            return false;
        }

        var sent = await _worker.SendAsync(type, data, _cts.Token).ConfigureAwait(false);
        if (sent)
        {
            Log.Info($"[{_address}] ПЕРЕСЫЛКА в сеанс: {type} ({data.Length} байт)", nameof(V2ScreenSession));
        }
        else
        {
            Log.Warn($"[{_address}] сеанс не подключён — {type} потеряна", nameof(V2ScreenSession));
        }

        return sent;
    }

    /// <summary>Кадры, курсор и состояние канала от сеанса — клиенту, как есть.</summary>
    private void ForwardFromWorker(CommandType type, byte[] data)
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        _ = SendToClientAsync(type, data);
    }

    private async Task SendToClientAsync(CommandType type, byte[] data)
    {
        try
        {
            await _protocol.Send(type, data, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"[{_address}] пересылка {type} клиенту не удалась: {ex.Message}",
                nameof(V2ScreenSession));
        }
    }

    private async Task HandleConfigAsync(byte[] data)
    {


        if (!BaseCommandData.TryDecode<ConfigSetCommand>(data, out var command, out var error) || command is null)
        {
            Log.Warn($"[{_address}] настройка передачи не разобрана: {error}", nameof(V2ScreenSession));
            return;
        }

        _config.ApplyFrom(command.Changes);

        // Отказы собираем: клиент покажет «значение подрезано», а не будет думать, что
        // настройка применилась как есть.
        var rejected = new List<ConfigRejection>();
        _config.Clamp(rejected);
        if (rejected.Count > 0)
        {
            Log.Warn($"[{_address}] настройка канала: не принято — {string.Join(", ", rejected)}",
                nameof(V2ScreenSession));
        }

        if (_pump is not null)
        {
            _pump.ApplySettings(BuildSettings(_config), _config.FrameRate ?? _defaultFrameRate);
            _pump.ApplyCursorSettings(_config.CursorEnabled ?? true, _config.CursorRate ?? 10);
        }

        Log.Info($"[{_address}] канал: кадров {_config.FrameRate}, JPEG {_config.JpegQuality}",
            nameof(V2ScreenSession));

        await _protocol.Send(new ConfigStateCommand(_config, rejected), _cts.Token).ConfigureAwait(false);
    }

    private static VideoEncoderSettings BuildSettings(TransferConfig config) => new()
    {
        JpegQuality = config.JpegQuality ?? 70,
        TileSize = config.TileSize ?? 64,
        OnlyChangedRegions = config.OnlyChangedRegions ?? true,
        KeyFrameIntervalMs = config.KeyFrameIntervalMs ?? 3000,
        ColorBits = config.ColorBits ?? 32,
    };

    private void OnClosed(Exception? reason)
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // уже отменено
        }

        if (_ticket is not null)
        {
            _tokens.Release(_ticket.Token);
            _ticket = null;
        }

        _completion.TrySetResult();

        Log.Info($"[{_address}] соединение закрыто{(reason is null ? string.Empty : ": " + reason.Message)}" +
                 (DescribeTraffic() is { Length: > 0 } summary ? "; " + summary : string.Empty),
            nameof(V2ScreenSession));
    }

    private string DescribeTraffic()
    {
        if (_protocol.SentCommands == 0 && _protocol.ReceivedCommands == 0)
        {
            return string.Empty;
        }

        return $"отправлено {_protocol.SentCommands} команд / {_protocol.SentBytes / 1024} КБ, " +
               $"принято {_protocol.ReceivedCommands} команд";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // уже отменено
        }

        if (_pumpTask is not null)
        {
            await Task.WhenAny(_pumpTask, Task.Delay(2000)).ConfigureAwait(false);
        }

        _pump?.Dispose();
        _source?.Dispose();

        // Уборка ввода: клавиши, зажатые в момент закрытия, отпускаем до закрытия протокола.
        ReleasePressedKeys();

        await _protocol.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
