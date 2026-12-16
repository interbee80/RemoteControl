using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Ответчик на UDP-запросы обнаружения: слушает порт и отвечает тому, кто спросил.
/// </summary>
/// <remarks>
/// Отвечает и на широковещательный запрос, и на запрос конкретному адресу — форма запроса одна,
/// поэтому «опознать ПК в сети» и «найти серверы в сети» обслуживает один и тот же код.
/// <para>
/// Датаграмма без метки, не разобранная или больше предела молча отбрасывается: на этом порту
/// может быть что угодно, и отвечать на всё подряд нельзя. Частота ответов одному адресу
/// ограничена, чтобы запросы не превратились в усилитель трафика. Ответ всегда уходит unicast
/// отправителю, а не в сеть.
/// </para>
/// </remarks>
public sealed class DiscoveryListener : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (int Count, long WindowStartMs)> _requests = new(StringComparer.Ordinal);
    private readonly Func<DiscoveryResponse> _responseFactory;
    private readonly int _port;
    private readonly IPAddress _bindAddress;

    private UdpClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _requestsHandled;
    private long _responsesSent;
    private long _rejected;

    /// <param name="responseFactory">Что отвечать: собирается на каждый запрос, чтобы версия и время были свежими.</param>
    /// <param name="port">UDP-порт обнаружения.</param>
    /// <param name="bindAddress">Адрес прослушивания (по умолчанию любой).</param>
    public DiscoveryListener(Func<DiscoveryResponse> responseFactory, int port = DiscoveryWire.DefaultPort,
        IPAddress? bindAddress = null)
    {
        _responseFactory = responseFactory ?? throw new ArgumentNullException(nameof(responseFactory));
        _port = port is > 0 and <= 65535 ? port : DiscoveryWire.DefaultPort;
        _bindAddress = bindAddress ?? IPAddress.Any;
    }

    /// <summary>Работает ли прослушивание.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _client is not null;
            }
        }
    }

    /// <summary>Порт, который слушаем.</summary>
    public int Port => _port;

    /// <summary>Сколько запросов разобрано.</summary>
    public long RequestsHandled => Interlocked.Read(ref _requestsHandled);

    /// <summary>Сколько ответов отправлено.</summary>
    public long ResponsesSent => Interlocked.Read(ref _responsesSent);

    /// <summary>Сколько датаграмм отброшено (чужая метка, мусор, частота).</summary>
    public long RejectedDatagrams => Interlocked.Read(ref _rejected);

    /// <summary>Последняя ошибка — для журнала.</summary>
    public string? LastError { get; private set; }

    /// <summary>Начинает слушать. Возвращает <c>false</c> с причиной в <see cref="LastError"/>.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_client is not null)
            {
                return true;
            }

            try
            {
                var client = new UdpClient(new IPEndPoint(_bindAddress, _port));
                client.EnableBroadcast = true;
                _client = client;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _loop = Task.Run(() => ReceiveLoopAsync(client, token), CancellationToken.None);
                Log.Info($"Обнаружение сервера: слушаю UDP {_bindAddress}:{_port}", nameof(DiscoveryListener));
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _client = null;
                Log.Warn($"Обнаружение сервера не запущено: {ex.Message}", nameof(DiscoveryListener));
                return false;
            }
        }
    }

    /// <summary>Останавливает прослушивание.</summary>
    public void Stop()
    {
        UdpClient? client;
        lock (_gate)
        {
            client = _client;
            _client = null;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }

        client?.Dispose();
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log.Debug($"Обнаружение: приём прерван: {ex.Message}", nameof(DiscoveryListener));
                return;
            }

            try
            {
                HandleDatagram(client, result);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _rejected);
                Log.Debug($"Обнаружение: датаграмма не обработана: {ex.Message}", nameof(DiscoveryListener));
            }
        }
    }

    private void HandleDatagram(UdpClient client, UdpReceiveResult result)
    {
        var payload = result.Buffer;
        if (payload.Length == 0 || payload.Length > DiscoveryWire.MaxDatagramBytes)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        DiscoveryRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DiscoveryRequest>(payload);
        }
        catch (JsonException)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        if (request is null ||
            !string.Equals(request.Magic, DiscoveryWire.Magic, StringComparison.Ordinal) ||
            string.IsNullOrEmpty(request.Nonce))
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        var key = result.RemoteEndPoint.Address.ToString();
        if (!AllowRate(key))
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        Interlocked.Increment(ref _requestsHandled);

        var response = _responseFactory();
        response.Nonce = request.Nonce;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
        client.Send(bytes, bytes.Length, result.RemoteEndPoint);
        Interlocked.Increment(ref _responsesSent);
    }

    /// <summary>Не больше <see cref="DiscoveryWire.RequestsPerSecondPerAddress"/> ответов в секунду одному адресу.</summary>
    private bool AllowRate(string address)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (!_requests.TryGetValue(address, out var state) || now - state.WindowStartMs >= 1000)
            {
                _requests[address] = (1, now);
                return true;
            }

            if (state.Count >= DiscoveryWire.RequestsPerSecondPerAddress)
            {
                return false;
            }

            _requests[address] = (state.Count + 1, state.WindowStartMs);
            return true;
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            _requests.Clear();
        }
    }
}
