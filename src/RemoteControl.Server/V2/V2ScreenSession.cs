using RemoteControl.Core.Video;
using RemoteControl.Core.Protocol.V2.Commands;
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
    private readonly CommandProtocol _protocol;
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
    private TransferConfig _config = TransferConfig.CreateDefault();
    private bool _loggedIn;
    private bool _bound;

    public V2ScreenSession(Stream stream, SessionTokenRegistry tokens, string passwordHash, string address,
        VideoEncoderSettings? settings = null, int frameRate = 15, CancellationToken serverToken = default)
    {
        _protocol = new CommandProtocol();
        _tokens = tokens;
        _passwordHash = passwordHash;
        _address = address;
        _defaultSettings = settings ?? new VideoEncoderSettings { KeyFrameIntervalMs = 2000 };
        _defaultFrameRate = frameRate;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        _protocol.Init(stream, _cts.Token).GetAwaiter().GetResult();
        _protocol.Recv += OnCommand;
        _protocol.Closed += (_, reason) => OnClosed(reason);
    }

    /// <summary>Адрес клиента — для журнала.</summary>
    public string Address => _address;

    /// <summary>Завершается, когда соединение закрыто.</summary>
    public Task Completion => _completion.Task;

    private void OnCommand(CommandType type, byte[] data)
    {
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
                    break;

                case CommandType.VideoKeyframeRequest:
                    // В режиме просмотра опорный кадр отправляется по смене геометрии;
                    // отдельный запрос просто игнорируем, поток идёт дальше.
                    Log.Debug($"[{_address}] запрос опорного кадра (режим просмотра)", nameof(V2ScreenSession));
                    break;

                case CommandType.MouseButton:
                    HandleMouseButton(data);
                    break;

                case CommandType.MouseWheel:
                    HandleMouseWheel(data);
                    break;

                case CommandType.Bye:
                    _protocol.Close();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[{_address}] обработка {type}: {ex.GetType().Name}: {ex.Message}", nameof(V2ScreenSession));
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
    private async Task HandleLoginAsync(byte[] data)
    {
        if (!BaseCommandData.TryDecode<LoginCommand>(data, out var command, out var error) || command is null)
        {
            await RejectLoginAsync(LoginStatus.BadRequest, error ?? "данные входа не разобраны").ConfigureAwait(false);
            return;
        }

        if (command.LoginType != LoginType.ServerPassword)
        {
            await RejectLoginAsync(LoginStatus.UnsupportedType,
                $"режим просмотра принимает только пароль сервера, пришло {command.LoginType}").ConfigureAwait(false);
            return;
        }

        if (!Core.Security.PasswordHasher.Verify(command.Password, _passwordHash))
        {
            await RejectLoginAsync(LoginStatus.BadCredentials, "неверный пароль сервера").ConfigureAwait(false);
            return;
        }

        _ticket = _tokens.Issue($"v2-{_address}");
        _loggedIn = true;
        await _protocol.Send(new LoginResultCommand(LoginStatus.Ok, null, _ticket.Token), _cts.Token)
            .ConfigureAwait(false);
        Log.Info($"[{_address}] вход выполнен, токен выдан", nameof(V2ScreenSession));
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
        await _protocol.Send(new BindOkCommand(BindStatus.Ok), _cts.Token).ConfigureAwait(false);
        Log.Info($"[{_address}] видео привязано, начинаю передачу экрана", nameof(V2ScreenSession));

        _source = new ScreenVideoSource();
        _pump = new ScreenStreamPump(_protocol, _source, _defaultSettings, _defaultFrameRate);
        _pumpTask = Task.Run(() => _pump.RunAsync(_cts.Token), CancellationToken.None);
    }

    private async Task HandleConfigAsync(byte[] data)
    {
        if (!_loggedIn)
        {
            return;
        }

        if (!BaseCommandData.TryDecode<ConfigSetCommand>(data, out var command, out var error) || command is null)
        {
            Log.Warn($"[{_address}] настройка передачи не разобрана: {error}", nameof(V2ScreenSession));
            return;
        }

        _config.ApplyFrom(command.Changes);
        _config.Clamp();

        if (_pump is not null)
        {
            _pump.ApplySettings(BuildSettings(_config), _config.FrameRate ?? _defaultFrameRate);
        }

        await _protocol.Send(new ConfigStateCommand(_config), _cts.Token).ConfigureAwait(false);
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
        await _protocol.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
