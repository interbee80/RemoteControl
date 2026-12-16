using System.Net.Sockets;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Exceptions;
using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Commands;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Interfaces;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Обмен командами поверх потока: формат <c>[u16 тип][u32 длина][данные]</c>, один цикл
/// приёма, один писатель. Общий для клиента и сервера; сторона задаётся наследником
/// (<see cref="ServerCommandProtocol"/>, <see cref="ClientCommandProtocol"/>), потому что
/// именно она решает, какие команды и в каком состоянии разрешены.
/// </summary>
/// <remarks>
/// Здесь живёт транспорт и служебные команды: <c>Ping</c> получает <c>Pong</c> безусловно —
/// проверка живучести нужна как раз тогда, когда сеанс ещё не открыт. Разрешена ли
/// остальная команда, решает <see cref="IsAllowed"/> наследника; одна и та же проверка
/// действует на приём и на отправку, поэтому забыть её в обработчике невозможно.
/// </remarks>
public abstract class CommandProtocol : IProtocol
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Заголовок отправки — один буфер на объект, используется только под <see cref="_sendLock"/>.
    /// Буфер приёма отдельный (см. цикл приёма): общий массив на оба направления — это ровно
    /// та ошибка, из-за которой в v1 кадры портились под нагрузкой.
    /// </summary>
    private readonly byte[] _sendHeader = new byte[CommandFraming.HeaderSize];

    private Stream? _stream;
    private DateTime _connectedUtc;
    private bool _connectionRecorded;
    private Task? _receiveLoop;
    private int _closed;
    private int _disposed;
    private long _sentCommands;
    private long _sentBytes;
    private long _receivedCommands;
    private long _receivedBytes;

    /// <summary>Сокет, который принадлежит протоколу и закрывается вместе с ним (может быть null).</summary>
    protected TcpClient? Client { get; set; }

    /// <summary>
    /// Разрешена ли команда в текущем состоянии сеанса. Одна проверка на оба направления:
    /// приём и отправку. Реализуется наследником — в нём же и вся политика ролей.
    /// </summary>
    protected abstract bool IsAllowed(CommandType type, CommandFlow flow);

    /// <summary>Подпись состояния для журнала: что именно не разрешено и почему.</summary>
    protected virtual string PolicyState => "сеанс";

    /// <summary>Можно ли отправить команду сейчас.</summary>
    public bool CanSend(CommandType type) => IsAllowed(type, CommandFlow.Sent);

    /// <summary>Можно ли принять команду сейчас.</summary>
    public bool CanReceive(CommandType type) => IsAllowed(type, CommandFlow.Received);

    /// <summary>
    /// Команды, пришедшие до первого подписчика. Цикл приёма стартует в <see cref="Init"/>,
    /// а подписка идёт следующей строкой вызывающего кода — в это окно попадает первая команда
    /// соединения (обычно вход), и раньше она пропадала молча.
    /// </summary>
    private readonly Queue<ReceivedCommand> _unhandled = new();

    /// <summary>Предел придержанных команд: подписчик подключается сразу, копить нечего.</summary>
    private const int MaxUnhandledCommands = 64;

    private readonly object _recvGate = new();
    private CommandReceivedHandler? _recvHandler;

    /// <summary>
    /// Пришла любая команда — до разбора и до проверки политики. Подписчику доступны тип и данные,
    /// поэтому он сам решает, что ему важно: клиенту так нужен, например, понг с версией сервера —
    /// служебные команды до обычного обработчика не доходят.
    /// </summary>
    public event CommandReceivedHandler? CommandReceived;

    /// <inheritdoc />
    /// <remarks>
    /// Подписка отдаёт и то, что уже пришло до неё: команда, отправленная сразу после
    /// подключения, не должна теряться.
    /// </remarks>
    public event CommandReceivedHandler? Recv
    {
        add
        {
            if (value is null)
            {
                return;
            }

            ReceivedCommand[] pending;
            lock (_recvGate)
            {
                _recvHandler += value;
                if (_unhandled.Count == 0)
                {
                    return;
                }

                pending = _unhandled.ToArray();
                _unhandled.Clear();
            }

            // Отдаём вне блокировки: обработчик вправе подписываться и отписываться сам.
            foreach (var command in pending)
            {
                Log.Debug($"Команда {command.Type} пришла до подписчика — отдаю при подписке",
                    nameof(CommandProtocol));
                Deliver(value, command.Type, command.Data);
            }
        }

        remove
        {
            lock (_recvGate)
            {
                _recvHandler -= value;
            }
        }
    }

    /// <summary>Соединение завершено. <c>null</c> — штатное закрытие, иначе причина.</summary>
    public event Action<CommandProtocol, Exception?>? Closed;

    /// <summary>Обмен идёт: протокол инициализирован и соединение не закрыто.</summary>
    public bool IsConnected => Volatile.Read(ref _closed) == 0 && _stream is not null;

    /// <summary>Причина закрытия: <c>null</c> — закрыли сами или удалённая сторона закрыла поток.</summary>
    public Exception? CloseReason { get; private set; }

    /// <summary>Время последней принятой команды (для контроля бездействия уровнем выше).</summary>
    public DateTime LastReceivedUtc { get; private set; } = DateTime.UtcNow;

    public long SentCommands => Interlocked.Read(ref _sentCommands);

    public long SentBytes => Interlocked.Read(ref _sentBytes);

    public long ReceivedCommands => Interlocked.Read(ref _receivedCommands);

    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);


    /// <inheritdoc />
    public Task Init(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        if (_stream is not null)
        {
            throw new InvalidOperationException("Init уже выполнен: протокол привязан к потоку.");
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            throw new InvalidOperationException("Протокол закрыт, привязывать поток поздно.");
        }

        _stream = stream;
        _connectedUtc = DateTime.UtcNow;
        LastReceivedUtc = _connectedUtc;
        _connectionRecorded = true;
        RemoteControlMetrics.RecordConnectionOpened();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
        Log.Debug($"Обмен командами запущен: {Describe(stream)}", nameof(CommandProtocol));
        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public async Task Send(CommandType type, ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        var stream = _stream ?? throw new InvalidOperationException(
            "Протокол не инициализирован: сначала вызовите Init.");

        if (Volatile.Read(ref _closed) != 0)
        {
            throw new InvalidOperationException("Соединение закрыто.");
        }

        if (data.Length > CommandFraming.MaxDataLength)
        {
            throw new ArgumentOutOfRangeException(nameof(data), data.Length,
                $"Данные команды больше предела {CommandFraming.MaxDataLength} байт.");
        }

        if (!CanSend(type))
        {
            // Не исключение: отправка идёт с горячего пути, и исключение из него погасило бы
            // поток. Но и молчать нельзя — это ошибка вызывающего, и она должна быть видна.
            RemoteControlMetrics.RecordCommand(type, CommandFlow.Dropped, data.Length);
            Log.Warn($"Команда {type} не отправлена: {PolicyState}", nameof(CommandProtocol));
            return;
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CommandFraming.WriteHeader(_sendHeader, type, data.Length);
            await stream.WriteAsync(_sendHeader, cancellationToken).ConfigureAwait(false);
            if (data.Length > 0)
            {
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }

            // Явный Flush не нужен: NetworkStream пишет сразу, SslStream сбрасывает запись
            // при каждой записи. FlushAsync на SslStream стоит дорого и на каждом кадре не нужен.
            Interlocked.Increment(ref _sentCommands);
            Interlocked.Add(ref _sentBytes, data.Length + CommandFraming.HeaderSize);
            RemoteControlMetrics.RecordCommand(type, CommandFlow.Sent, data.Length);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Подключение к серверу по TCP и запуск обмена. Сторону задаёт наследник.</summary>
    protected static async Task<TProtocol> ConnectCoreAsync<TProtocol>(string host, int port,
        CancellationToken cancellationToken = default)
        where TProtocol : CommandProtocol, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            var protocol = new TProtocol { Client = client };
            await protocol.Init(client.GetStream(), cancellationToken).ConfigureAwait(false);
            return protocol;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Приём соединения и запуск обмена. Сторону задаёт наследник.</summary>
    protected static async Task<TProtocol> AcceptCoreAsync<TProtocol>(TcpListener listener,
        CancellationToken cancellationToken = default)
        where TProtocol : CommandProtocol, new()
    {
        ArgumentNullException.ThrowIfNull(listener);
        var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            client.NoDelay = true;
            var protocol = new TProtocol { Client = client };
            await protocol.Init(client.GetStream(), cancellationToken).ConfigureAwait(false);
            return protocol;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var stream = _stream!;

        // Буфер приёма — свой, отдельный от буфера отправки: заголовок читается в несколько
        // чтений, и общий массив на этом месте уже ломал обмен.
        var header = new byte[CommandFraming.HeaderSize];
        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false))
                {
                    break; // поток закрыт удалённой стороной между командами — это штатный конец
                }

                if (!CommandFraming.TryReadHeader(header, out var type, out var length))
                {
                    RemoteControlMetrics.RecordCommand(CommandType.Unknown, CommandFlow.Failed, CommandFraming.HeaderSize);
                    throw new ProtocolException(
                        "Некорректный заголовок команды: " + Convert.ToHexString(header) +
                        ". Синхронизация обмена потеряна.");
                }

                byte[] data;
                if (length == 0)
                {
                    data = [];
                }
                else
                {
                    data = new byte[length];
                    if (!await ReadExactlyAsync(stream, data, cancellationToken).ConfigureAwait(false))
                    {
                        throw new ProtocolException("Обрыв соединения внутри команды.");
                    }
                }

                LastReceivedUtc = DateTime.UtcNow;

                // Событие обо всех командах: до обработчика служебные не доходят, а подписчику
                // они нужны (например, понг с версией сервера).
                CommandReceived?.Invoke(type, data);

                Interlocked.Increment(ref _receivedCommands);
                Interlocked.Add(ref _receivedBytes, length + CommandFraming.HeaderSize);
                RemoteControlMetrics.RecordCommand(type, CommandFlow.Received, length);

                // Служебные команды разбираются здесь, безусловно и до всякой авторизации:
                // проверка живучести нужна именно тогда, когда сеанс ещё не открыт.
                if (await TryHandleServiceCommandAsync(type, data, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                if (!IsAllowed(type, CommandFlow.Received))
                {
                    // Правило соблюдается отбрасыванием: рвать соединение из-за одной команды
                    // не за что — разбираться с нарушителем дело уровня выше. Отметка в метриках
                    // и журнале нужна, чтобы попытка была видна.
                    RemoteControlMetrics.RecordCommand(type, CommandFlow.Dropped, length);
                    Log.Warn($"Команда {type} отброшена: {PolicyState}", nameof(CommandProtocol));
                    continue;
                }

                RaiseRecv(type, data);
            }
        }
        catch (OperationCanceledException)
        {
            // штатное закрытие
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            CloseInternal(failure);
        }
    }

    /// <summary>
    /// Служебные команды, которые базовый класс разбирает сам и безусловно: проверка
    /// живучести и вежливое завершение. Возвращает <c>true</c>, если команда обработана
    /// и отдавать её обработчику не нужно.
    /// </summary>
    private async Task<bool> TryHandleServiceCommandAsync(CommandType type, byte[] data,
        CancellationToken cancellationToken)
    {
        _ = data;
        switch (type)
        {
            case CommandType.Ping:
                // Пинг отвечается всегда: им проверяют живость как раз тогда, когда сеанс
                // ещё не открыт. Ответ уходит здесь же, обработчику команда не нужна.
                try
                {
                    // Расширение вызывается явно: внутри класса собственный Send перекрывает его.
                    await ProtocolCommandExtensions.Send(this, new PongCommand(), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Ответ на пинг не отправлен: {ex.Message}", nameof(CommandProtocol));
                }

                return true;

            case CommandType.Pong:
                // Ответ на наш пинг: живость уже отмечена временем приёма. Но если сервер прислал
                // данные, отдаём команду подписчикам: в Pong едет версия сервера, и клиент
                // показывает её в списке подключений.
                if (data.Length > 0)
                {
                    RaiseRecv(type, data);
                }

                return true;

            case CommandType.Bye:
                Log.Debug("Соединение закрыто другой стороной (Bye).", nameof(CommandProtocol));
                Close();
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Вызов обработчика. Список подписчиков не перебирается через GetInvocationList:
    /// это выделение памяти на каждую команду, то есть на горячем пути. Плата — если
    /// обработчик бросит исключение, следующие подписчики в этом вызове не получат команду;
    /// поэтому исключение обработчика гасится и пишется в журнал.
    /// </summary>
    private void RaiseRecv(CommandType type, byte[] data)
    {
        CommandReceivedHandler? handler;
        lock (_recvGate)
        {
            handler = _recvHandler;
            if (handler is null)
            {
                // Придержать, а не выбросить: потерянный вход выглядит как «сервер не ответил».
                if (_unhandled.Count >= MaxUnhandledCommands)
                {
                    _unhandled.Dequeue();
                }

                _unhandled.Enqueue(new ReceivedCommand(type, data));
                return;
            }
        }

        Deliver(handler, type, data);
    }

    private static void Deliver(CommandReceivedHandler handler, CommandType type, byte[] data)
    {
        try
        {
            handler(type, data);
        }
        catch (Exception ex)
        {
            Log.Warn($"Обработчик команды {type} бросил исключение: {ex.GetType().Name}: {ex.Message}",
                nameof(CommandProtocol));
        }
    }

    private static async ValueTask<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                if (offset == 0)
                {
                    return false;
                }

                throw new ProtocolException("Обрыв соединения внутри команды.");
            }

            offset += read;
        }

        return true;
    }

    /// <summary>
    /// Закрывает соединение, не дожидаясь цикла приёма: нужно, когда закрытие инициируется из
    /// обработчика команды — то есть из самого цикла приёма.
    /// </summary>
    public void Close() => CloseInternal(null);

    private void CloseInternal(Exception? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        CloseReason = reason;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // протокол уже освобождён
        }

        try
        {
            _stream?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug($"Ошибка закрытия потока обмена: {ex.Message}", nameof(CommandProtocol));
        }

        if (reason is not null)
        {
            Log.Debug($"Обмен командами завершён с ошибкой: {reason.GetType().Name}: {reason.Message}",
                nameof(CommandProtocol));
        }

        if (_connectionRecorded)
        {
            _connectionRecorded = false;
            RemoteControlMetrics.RecordConnectionClosed(reason is not null,
                (DateTime.UtcNow - _connectedUtc).TotalSeconds);

            Log.Debug($"Обмен командами завершён ({(reason is null ? "штатное закрытие" : "с ошибкой")}): " +
                      $"отправлено {SentCommands} команд / {SentBytes} байт, " +
                      $"принято {ReceivedCommands} команд / {ReceivedBytes} байт; " +
                      "разбивка по типам — метрики Meter «RemoteControl».", nameof(CommandProtocol));
        }

        var closed = Closed;
        if (closed is null)
        {
            return;
        }

        try
        {
            closed(this, reason);
        }
        catch (Exception ex)
        {
            Log.Warn($"Обработчик закрытия бросил исключение: {ex.Message}", nameof(CommandProtocol));
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Повторный вызов должен быть безопасен: освобождение идёт и из обработчиков,
        // и из using — второй раз освобождать _cts нельзя.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CloseInternal(null);

        if (_receiveLoop is not null)
        {
            // Ждём цикл приёма, но не бесконечно: при закрытом сокете он завершается сам.
            await Task.WhenAny(_receiveLoop, Task.Delay(2000)).ConfigureAwait(false);
        }

        Client?.Dispose();

        // _sendLock намеренно не освобождается: SemaphoreSlim без AvailableWaitHandle
        // не держит ресурсов, а Dispose во время отправки дал бы ObjectDisposedException.
        _cts.Dispose();
    }

    private static string Describe(Stream stream)
    {
        if (stream is NetworkStream network)
        {
            var endpoint = network.Socket.RemoteEndPoint ?? network.Socket.LocalEndPoint;
            return endpoint?.ToString() ?? "tcp";
        }

        return stream.GetType().Name;
    }
}
