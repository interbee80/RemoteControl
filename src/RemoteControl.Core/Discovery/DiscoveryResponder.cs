using System.Net;
using System.Net.Sockets;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Discovery;

/// <summary>
/// Слушатель UDP-запросов обнаружения на сервере.
/// Отвечает unicast-пакетом только на корректный запрос с нашей меткой и версией,
/// ограничивает частоту ответов на адрес (защита от использования как усилителя)
/// и никогда не передаёт ничего секретного.
/// </summary>
public sealed class DiscoveryResponder : IDisposable
{
    private readonly int _port;
    private readonly IPAddress _bindAddress;
    private readonly Func<DiscoveryResponseDto> _responseFactory;
    private readonly object _gate = new();
    private readonly Dictionary<string, RateEntry> _rates = new();

    private UdpClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _disposed;
    private long _requests;
    private long _responses;
    private long _rejected;

    public DiscoveryResponder(int port, Func<DiscoveryResponseDto> responseFactory,
        string bindAddress = "0.0.0.0")
    {
        _port = port is > 0 and < 65536 ? port : DiscoveryProtocol.DefaultPort;
        _responseFactory = responseFactory ?? throw new ArgumentNullException(nameof(responseFactory));
        _bindAddress = IPAddress.TryParse(bindAddress, out var parsed) ? parsed : IPAddress.Any;
    }

    public bool IsRunning => _client is not null;

    public int Port => _port;

    public long RequestsHandled => Interlocked.Read(ref _requests);
    public long ResponsesSent => Interlocked.Read(ref _responses);
    public long RejectedDatagrams => Interlocked.Read(ref _rejected);

    public string? LastError { get; private set; }

    public bool Start()
    {
        if (_client is not null)
        {
            return true;
        }

        try
        {
            var client = new UdpClient(new IPEndPoint(_bindAddress, _port));
            client.EnableBroadcast = true;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            _client = client;
        }
        catch (Exception ex)
        {
            LastError = $"Не удалось занять UDP-порт {_port}: {ex.Message}";
            Log.Warn(LastError, nameof(DiscoveryResponder));
            return false;
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => ListenLoopAsync(_cts.Token));

        Log.Info($"Обнаружение серверов включено: UDP {_bindAddress}:{_port} " +
                 "(ответ на широковещательный запрос)", nameof(DiscoveryResponder));
        return true;
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        var client = _client;
        if (client is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                // На Windows ICMP «порт недоступен» от предыдущего ответа приводит к
                // ConnectionReset на UDP-сокете — это не повод останавливать слушатель.
                Log.Debug($"UDP-приём: {ex.SocketErrorCode}", nameof(DiscoveryResponder));
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log.Warn($"UDP-приём: {ex.Message}", nameof(DiscoveryResponder));
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                HandleDatagram(client, result);
            }
            catch (Exception ex)
            {
                Log.Debug($"Обработка запроса обнаружения: {ex.Message}", nameof(DiscoveryResponder));
            }
        }
    }

    private void HandleDatagram(UdpClient client, UdpReceiveResult result)
    {
        var remote = result.RemoteEndPoint;
        var payload = result.Buffer;

        if (payload.Length is 0 or > DiscoveryProtocol.MaxDatagramBytes)
        {
            Interlocked.Increment(ref _rejected);
            Log.Debug($"Обнаружение: отброшен датаграмм размером {payload.Length} от {remote}",
                nameof(DiscoveryResponder));
            return;
        }

        DiscoveryRequestDto? request;
        try
        {
            request = RcJson.Deserialize<DiscoveryRequestDto>(payload);
        }
        catch
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        if (request is null ||
            !string.Equals(request.Magic, DiscoveryProtocol.Magic, StringComparison.Ordinal) ||
            request.Version > DiscoveryProtocol.Version)
        {
            Interlocked.Increment(ref _rejected);
            Log.Debug($"Обнаружение: некорректный запрос от {remote}", nameof(DiscoveryResponder));
            return;
        }

        if (!AllowRequest(remote.Address))
        {
            Interlocked.Increment(ref _rejected);
            Log.Debug($"Обнаружение: превышена частота запросов от {remote.Address}", nameof(DiscoveryResponder));
            return;
        }

        Interlocked.Increment(ref _requests);

        var response = _responseFactory();
        response.Nonce = request.Nonce ?? string.Empty;
        response.Version = DiscoveryProtocol.Version;

        var bytes = RcJson.Serialize(response);
        client.Send(bytes, bytes.Length, remote);
        Interlocked.Increment(ref _responses);

        Log.Debug($"Обнаружение: отвечено {remote} (запрос от «{request.ClientName ?? "?"}»)",
            nameof(DiscoveryResponder));
    }

    /// <summary>Простое ограничение частоты: не более N запросов в секунду с одного адреса.</summary>
    private bool AllowRequest(IPAddress address)
    {
        var key = address.ToString();
        var now = Environment.TickCount64;

        lock (_gate)
        {
            if (_rates.Count > 256)
            {
                // Чистим устаревшие записи, чтобы словарь не рос бесконечно.
                var stale = _rates.Where(pair => now - pair.Value.WindowStartMs > 5000)
                    .Select(pair => pair.Key).ToList();
                foreach (var item in stale)
                {
                    _rates.Remove(item);
                }
            }

            if (!_rates.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 1000)
            {
                _rates[key] = new RateEntry { Count = 1, WindowStartMs = now };
                return true;
            }

            if (entry.Count >= DiscoveryProtocol.RequestsPerSecondPerAddress)
            {
                return false;
            }

            entry.Count++;
            return true;
        }
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            _client?.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // ignore
        }

        _loop = null;
        _client = null;
        Log.Info("Обнаружение серверов остановлено.", nameof(DiscoveryResponder));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _cts?.Dispose();
        _cts = null;
    }

    private sealed class RateEntry
    {
        public int Count;
        public long WindowStartMs;
    }
}
