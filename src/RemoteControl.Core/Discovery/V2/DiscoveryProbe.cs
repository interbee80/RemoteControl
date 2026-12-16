using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Клиентская сторона обнаружения: спрашивает «кто здесь сервер» — широковещательно по всей
/// сети или конкретному адресу.
/// </summary>
/// <remarks>
/// Один и тот же запрос обслуживает две задачи: найти серверы в сети (широковещательно) и
/// проверить, жив ли конкретный ПК из списка подключений (unicast на его адрес). Ответы
/// собираются все, кто успел ответить за отведённое время; чужие и просроченные отбрасываются
/// по nonce.
/// </remarks>
public static class DiscoveryProbe
{
    /// <summary>
    /// Проверяет один адрес: отправляет запрос на порт обнаружения и ждёт ответ.
    /// Возвращает <c>null</c>, если никто не ответил за отведённое время.
    /// </summary>
    public static async Task<DiscoveryAnswer?> ProbeAsync(IPAddress address, int port,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var answers = await SendAsync([address], port, timeout, cancellationToken).ConfigureAwait(false);
        return answers.FirstOrDefault();
    }

    /// <summary>
    /// Проверяет адрес по имени хоста: имя разрешается в адреса, спрашиваем первый ответивший.
    /// </summary>
    public static async Task<DiscoveryAnswer?> ProbeAsync(string host, int port,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Обнаружение: имя «{host}» не разрешилось: {ex.Message}", nameof(DiscoveryProbe));
            return null;
        }

        var targets = addresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (targets.Length == 0)
        {
            return null;
        }

        var answers = await SendAsync(targets, port, timeout, cancellationToken).ConfigureAwait(false);
        return answers.FirstOrDefault();
    }

    /// <summary>
    /// Широковещательный поиск: запрос уходит на все широковещательные адреса локальных сетей
    /// (и на общий 255.255.255.255), ответы собираются до истечения времени ожидания.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveryAnswer>> ScanAsync(int port,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var targets = GetBroadcastTargets();
        return await SendAsync(targets, port, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Адреса для широковещательной рассылки: направленный broadcast каждой IPv4-сети плюс общий.
    /// </summary>
    public static IReadOnlyList<IPAddress> GetBroadcastTargets()
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var mask = unicast.IPv4Mask;
                    if (mask is null)
                    {
                        continue;
                    }

                    var addressBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = mask.GetAddressBytes();
                    if (addressBytes.Length != 4 || maskBytes.Length != 4)
                    {
                        continue;
                    }

                    var broadcast = new byte[4];
                    var usable = false;
                    for (var i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(addressBytes[i] | (byte)~maskBytes[i]);
                        usable |= broadcast[i] != 0;
                    }

                    if (!usable)
                    {
                        continue;
                    }

                    var candidate = new IPAddress(broadcast);
                    if (!targets.Contains(candidate))
                    {
                        targets.Add(candidate);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Обнаружение: список широковещательных адресов не получен: {ex.Message}",
                nameof(DiscoveryProbe));
        }

        return targets;
    }

    private static async Task<IReadOnlyList<DiscoveryAnswer>> SendAsync(IReadOnlyCollection<IPAddress> targets,
        int port, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (port is <= 0 or > 65535)
        {
            port = DiscoveryWire.DefaultPort;
        }

        var wait = timeout ?? DiscoveryWire.DefaultTimeout;
        var nonce = Guid.NewGuid().ToString("N");
        var request = new DiscoveryRequest
        {
            Nonce = nonce,
            ClientName = Environment.MachineName,
            ClientVersion = Util.BuildVersion.Current,
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(request);
        var answers = new List<DiscoveryAnswer>();
        var sentUtc = DateTime.UtcNow;

        using var client = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        try
        {
            foreach (var target in targets)
            {
                var endpoint = new IPEndPoint(target, port);
                try
                {
                    await client.SendAsync(payload, endpoint, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Один недоступный адрес (например, broadcast отключён) не должен ломать проверку остальных.
                    Log.Debug($"Обнаружение: запрос на {endpoint} не отправлен: {ex.Message}",
                        nameof(DiscoveryProbe));
                }
            }

            var deadline = DateTime.UtcNow + wait;
            while (DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                receiveCts.CancelAfter(remaining);

                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(receiveCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Debug($"Обнаружение: ответ не принят: {ex.Message}", nameof(DiscoveryProbe));
                    break;
                }

                if (result.Buffer.Length == 0 || result.Buffer.Length > DiscoveryWire.MaxDatagramBytes)
                {
                    continue;
                }

                DiscoveryResponse? response;
                try
                {
                    response = JsonSerializer.Deserialize<DiscoveryResponse>(result.Buffer);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (response is null ||
                    !string.Equals(response.Magic, DiscoveryWire.Magic, StringComparison.Ordinal) ||
                    !string.Equals(response.Nonce, nonce, StringComparison.Ordinal))
                {
                    continue;
                }

                var rtt = (DateTime.UtcNow - sentUtc).TotalMilliseconds;
                answers.Add(new DiscoveryAnswer(result.RemoteEndPoint.Address, response, rtt));
            }
        }
        finally
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return answers;
    }
}
