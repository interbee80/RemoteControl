using System.Threading.Channels;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;

#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RpcException : Exception
{
    public RpcException(string method, string error) : base($"RPC «{method}»: {error}") => Method = method;

    public string Method { get; }
}

/// <summary>
/// Сессия протокола поверх <see cref="MessageChannel"/>: насос приёма, обработка ping/pong,
/// запрос-ответ (RPC) и очередь «горячих» кадров, чтобы видео не тормозило управление.
/// </summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RcConnection : IAsyncDisposable
{
    private readonly MessageChannel _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, PendingRequest> _pending = new();
    private readonly Channel<RcMessage> _hotPath;
    private readonly object _pendingGate = new();
    private readonly TimeSpan _requestTimeout;

    private Task? _receiveLoop;
    private Task? _dispatchLoop;
    private int _nextId = 1;
    private int _closed;
    private long _droppedHotPathFrames;

    public RcConnection(MessageChannel channel, string role, TimeSpan? requestTimeout = null)
    {
        _channel = channel;
        Role = role;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        _hotPath = System.Threading.Channels.Channel.CreateBounded<RcMessage>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    }

    /// <summary>«server» или «client» — для журнала.</summary>
    public string Role { get; }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public MessageChannel Channel => _channel;

    public DateTime LastReceiveUtc => _channel.LastReceiveUtc;

    public long DroppedHotPathFrames => Interlocked.Read(ref _droppedHotPathFrames);

    /// <summary>Обработчик неслужебных сообщений (видео, звук, ввод, события).</summary>
    public Func<RcConnection, RcMessage, Task>? MessageHandler { get; set; }

    /// <summary>Вызывается один раз при закрытии соединения.</summary>
    public Action<RcConnection, Exception?>? Closed { get; set; }

    public Exception? CloseReason { get; private set; }

    public void Start()
    {
        _receiveLoop ??= Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _dispatchLoop ??= Task.Run(() => DispatchLoopAsync(_cts.Token));
    }

    public Task SendJsonAsync<T>(MessageType type, T value, CancellationToken cancellationToken)
        => _channel.SendJsonAsync(type, value, cancellationToken).AsTask();

    public Task SendRawAsync(MessageType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        => _channel.SendAsync(type, payload, FrameFlags.None, cancellationToken).AsTask();

    public async Task SendEventAsync(string name, object? payload, CancellationToken cancellationToken)
    {
        var dto = new RpcEventDto { Name = name };
        if (payload is not null)
        {
            dto.Payload = JsonSerializer.SerializeToElement(payload, RcJson.Options);
        }

        await SendJsonAsync(MessageType.Event, dto, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Вызов метода сервера. Возвращает payload ответа (JsonElement) или null.</summary>
    public async Task<JsonElement?> RequestAsync(string method, object? payload, CancellationToken cancellationToken)
        => await RequestAsync(method, payload, _requestTimeout, cancellationToken).ConfigureAwait(false);

    public async Task<JsonElement?> RequestAsync(string method, object? payload, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            throw new RpcException(method, "соединение закрыто");
        }

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<RpcResponseDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            _pending[id] = new PendingRequest(method, tcs);
        }

        try
        {
            var request = new RpcRequestDto { Id = id, Method = method };
            if (payload is not null)
            {
                request.Payload = JsonSerializer.SerializeToElement(payload, RcJson.Options);
            }

            await SendJsonAsync(MessageType.Request, request, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await using var registration = timeoutCts.Token.Register(() =>
            {
                if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetException(new RpcException(method, $"таймаут {timeout.TotalSeconds:0.#} с"));
                }
                else
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
            }).ConfigureAwait(false);

            var response = await tcs.Task.ConfigureAwait(false);
            if (!response.Ok)
            {
                throw new RpcException(method, response.Error ?? "неизвестная ошибка");
            }

            return response.Payload;
        }
        finally
        {
            lock (_pendingGate)
            {
                _pending.Remove(id);
            }
        }
    }

    /// <summary>Вызов с десериализацией ответа в тип.</summary>
    public async Task<T?> RequestAsync<T>(string method, object? payload, CancellationToken cancellationToken)
    {
        var element = await RequestAsync(method, payload, cancellationToken).ConfigureAwait(false);
        return element is null || element.Value.ValueKind == JsonValueKind.Null
            ? default
            : element.Value.Deserialize<T>(RcJson.Options);
    }

    /// <summary>Вызов с десериализацией ответа и явным таймаутом.</summary>
    public async Task<T?> RequestAsync<T>(string method, object? payload, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var element = await RequestAsync(method, payload, timeout, cancellationToken).ConfigureAwait(false);
        return element is null || element.Value.ValueKind == JsonValueKind.Null
            ? default
            : element.Value.Deserialize<T>(RcJson.Options);
    }

    /// <summary>Обработчик RPC на стороне сервера.</summary>
    public Func<RcConnection, string, JsonElement?, Task<object?>>? RequestHandler { get; set; }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var message = await _channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                switch (message.Type)
                {
                    case MessageType.Ping:
                        var ping = message.Deserialize<PingDto>() ?? new PingDto();
                        await SendJsonAsync(MessageType.Pong, new PingDto
                        {
                            Ticks = ping.Ticks,
                            UtcUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }, cancellationToken).ConfigureAwait(false);
                        break;

                    case MessageType.Pong:
                        var pong = message.Deserialize<PingDto>();
                        if (pong is not null)
                        {
                            CompletePing(pong);
                        }

                        break;

                    case MessageType.Response:
                        var response = message.Deserialize<RpcResponseDto>();
                        if (response is not null)
                        {
                            CompleteRequest(response);
                        }

                        break;

                    case MessageType.Disconnect:
                        var bye = message.Deserialize<DisconnectDto>();
                        failure = new RcProtocolException($"Удалённая сторона разорвала связь: {bye?.Code} {bye?.Reason}");
                        break;

                    case MessageType.Request when RequestHandler is not null:
                        _ = Task.Run(() => HandleRequestAsync(message), cancellationToken);
                        break;

                    default:
                        if (!_hotPath.Writer.TryWrite(message))
                        {
                            Interlocked.Increment(ref _droppedHotPathFrames);
                        }

                        break;
                }

                if (failure is not null)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатное завершение
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (failure is not null)
            {
                Log.Debug($"[{Role}] соединение завершено: {RcJson.Describe(failure)}", nameof(RcConnection));
            }

            CloseInternal(failure);
        }
    }

    private readonly Dictionary<long, TaskCompletionSource<PingDto>> _pings = new();

    private void CompletePing(PingDto pong)
    {
        lock (_pendingGate)
        {
            if (_pings.Remove(pong.Ticks, out var tcs))
            {
                tcs.TrySetResult(pong);
            }
        }
    }

    /// <summary>Измерение задержки «клиент-сервер-клиент».</summary>
    public async Task<TimeSpan?> MeasureRoundtripAsync(CancellationToken cancellationToken)
    {
        var ticks = DateTime.UtcNow.Ticks;
        var tcs = new TaskCompletionSource<PingDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            _pings[ticks] = tcs;
        }

        try
        {
            await SendJsonAsync(MessageType.Ping, new PingDto { Ticks = ticks }, cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var registration = timeout.Token.Register(() => tcs.TrySetCanceled()).ConfigureAwait(false);
            await tcs.Task.ConfigureAwait(false);
            return TimeSpan.FromTicks(DateTime.UtcNow.Ticks - ticks);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            lock (_pendingGate)
            {
                _pings.Remove(ticks);
            }
        }
    }

    private void CompleteRequest(RpcResponseDto response)
    {
        TaskCompletionSource<RpcResponseDto>? tcs;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(response.Id, out var pending))
            {
                return;
            }

            tcs = pending.Completion;
        }

        tcs.TrySetResult(response);
    }

    private async Task HandleRequestAsync(RcMessage message)
    {
        var request = message.Deserialize<RpcRequestDto>();
        if (request is null || RequestHandler is null)
        {
            return;
        }

        var response = new RpcResponseDto { Id = request.Id };
        try
        {
            var result = await RequestHandler(this, request.Method, request.Payload).ConfigureAwait(false);
            response.Ok = true;
            if (result is not null)
            {
                response.Payload = JsonSerializer.SerializeToElement(result, RcJson.Options);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            response.Ok = false;
            response.Error = ex is RpcException rpc ? rpc.Message : RcJson.Describe(ex);
            Log.Warn($"Ошибка обработки {request.Method}: {response.Error}", Role);
        }

        try
        {
            await SendJsonAsync(MessageType.Response, response, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Не удалось отправить ответ на {request.Method}: {ex.Message}", Role);
        }
    }

    private async Task DispatchLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _hotPath.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_hotPath.Reader.TryRead(out var message))
                {
                    var handler = MessageHandler;
                    if (handler is null)
                    {
                        continue;
                    }

                    try
                    {
                        await handler(this, message).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Ошибка обработки кадра {message.Type}: {RcJson.Describe(ex)}", Role);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатное завершение
        }
        catch (Exception ex)
        {
            Log.Debug($"Очередь обмена остановлена: {RcJson.Describe(ex)}", Role);
        }
    }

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
        catch
        {
            // ignore
        }

        _hotPath.Writer.TryComplete();

        List<PendingRequest> pending;
        lock (_pendingGate)
        {
            pending = _pending.Values.ToList();
            _pending.Clear();
            foreach (var tcs in _pings.Values)
            {
                tcs.TrySetCanceled();
            }

            _pings.Clear();
        }

        foreach (var item in pending)
        {
            item.Completion.TrySetException(new RpcException(item.Method, "соединение закрыто"));
        }

        try
        {
            Closed?.Invoke(this, reason);
        }
        catch (Exception ex)
        {
            Log.Debug($"Обработчик закрытия бросил исключение: {ex.Message}", Role);
        }
    }

    /// <summary>Инициирует корректное закрытие с уведомлением удалённой стороны.</summary>
    public async Task CloseAsync(string code = DisconnectCodes.Normal, string? reason = null)
    {
        if (IsClosed)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendJsonAsync(MessageType.Disconnect, new DisconnectDto { Code = code, Reason = reason }, cts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // удалённая сторона могла уже отключиться
        }

        CloseInternal(new RcProtocolException($"Локальное закрытие: {code} {reason}"));
    }

    public async ValueTask DisposeAsync()
    {
        CloseInternal(null);
        try
        {
            if (_receiveLoop is not null)
            {
                await Task.WhenAny(_receiveLoop, Task.Delay(1500)).ConfigureAwait(false);
            }

            if (_dispatchLoop is not null)
            {
                await Task.WhenAny(_dispatchLoop, Task.Delay(1500)).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignore
        }

        await _channel.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private readonly record struct PendingRequest(
        string Method,
        TaskCompletionSource<RpcResponseDto> Completion);
}
