using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Discovery;

/// <summary>
/// Широковещательный поиск серверов RemoteControl в локальной сети.
/// Клиент рассылает UDP-запрос на адреса широковещательной рассылки всех активных
/// интерфейсов и собирает ответы серверов. Каждый запрос помечается случайным nonce,
/// поэтому в результаты попадают только ответы на наш запрос.
/// </summary>
public static class DiscoveryScanner
{
    /// <summary>Адреса для широковещательной рассылки: 255.255.255.255 и направленные адреса подсетей.</summary>
    public static IReadOnlyList<IPAddress> GetBroadcastTargets(bool includeLoopback = true)
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };

        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up ||
                    network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = network.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    var addressBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = unicast.IPv4Mask.GetAddressBytes();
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

                    if (usable)
                    {
                        var candidate = new IPAddress(broadcast);
                        if (!targets.Contains(candidate))
                        {
                            targets.Add(candidate);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось определить адреса рассылки: {ex.Message}", nameof(DiscoveryScanner));
        }

        if (includeLoopback && !targets.Contains(IPAddress.Loopback))
        {
            targets.Add(IPAddress.Loopback);
        }

        return targets;
    }

    /// <summary>Выполнить поиск серверов. Ответы возвращаются по мере поступления.</summary>
    public static async Task<IReadOnlyList<DiscoveryResult>> ScanAsync(DiscoveryScanOptions options,
        IProgress<DiscoveryResult>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var port = options.Port is > 0 and < 65536 ? options.Port : DiscoveryProtocol.DefaultPort;
        var nonce = Guid.NewGuid().ToString("N");
        var results = new List<DiscoveryResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var request = new DiscoveryRequestDto
        {
            Nonce = nonce,
            ClientName = options.ClientName,
            ClientVersion = options.ClientVersion,
        };

        var payload = RcJson.Serialize(request);
        var targets = GetBroadcastTargets(options.IncludeLoopback);

        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.EnableBroadcast = true;
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

        var deadline = DateTime.UtcNow + options.Timeout;
        var sentAt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        Log.Info($"Поиск серверов: UDP-запрос на порт {port}, адресов {targets.Count} " +
                 $"({string.Join(", ", targets)})", nameof(DiscoveryScanner));

        try
        {
            for (var attempt = 0; attempt < Math.Max(1, options.Attempts); attempt++)
            {
                var stamp = Environment.TickCount64;
                foreach (var target in targets)
                {
                    try
                    {
                        await client.SendAsync(payload, payload.Length, new IPEndPoint(target, port))
                            .ConfigureAwait(false);
                        sentAt[target.ToString()] = stamp;
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"Не удалось отправить запрос на {target}: {ex.Message}",
                            nameof(DiscoveryScanner));
                    }
                }

                if (attempt + 1 < Math.Max(1, options.Attempts))
                {
                    await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                }
            }

            while (DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                using var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                receiveTimeout.CancelAfter(remaining);

                UdpReceiveResult received;
                try
                {
                    received = await client.ReceiveAsync(receiveTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    // ICMP «порт недоступен» на Windows приводит к ConnectionReset — продолжаем ждать.
                    Log.Debug($"UDP-приём при поиске: {ex.SocketErrorCode}", nameof(DiscoveryScanner));
                    continue;
                }

                var response = TryParse(received.Buffer, nonce);
                if (response is null)
                {
                    continue;
                }

                var key = $"{received.RemoteEndPoint.Address}|{response.Port}";
                if (!seen.Add(key))
                {
                    continue;
                }

                sentAt.TryGetValue(received.RemoteEndPoint.Address.ToString(), out var sentStamp);
                var rtt = sentStamp == 0 ? 0 : Math.Max(0, Environment.TickCount64 - sentStamp);

                var result = new DiscoveryResult
                {
                    Address = received.RemoteEndPoint.Address,
                    Response = response,
                    RoundtripMs = rtt,
                };

                results.Add(result);
                Log.Info($"Найден сервер «{result.DisplayName}» по адресу {result.AddressText} " +
                         $"(задержка ~{rtt} мс, {result.Capabilities})", nameof(DiscoveryScanner));

                try
                {
                    progress?.Report(result);
                }
                catch (Exception ex)
                {
                    Log.Debug($"Обработчик результатов поиска: {ex.Message}", nameof(DiscoveryScanner));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // поиск прерван пользователем
        }
        catch (Exception ex)
        {
            Log.Warn($"Поиск серверов: {ex.Message}", nameof(DiscoveryScanner));
        }

        Log.Info($"Поиск серверов завершён: найдено {results.Count}.", nameof(DiscoveryScanner));
        return results;
    }

    private static DiscoveryResponseDto? TryParse(byte[] payload, string expectedNonce)
    {
        if (payload.Length is 0 or > DiscoveryProtocol.MaxDatagramBytes * 4)
        {
            return null;
        }

        DiscoveryResponseDto? response;
        try
        {
            response = RcJson.Deserialize<DiscoveryResponseDto>(payload);
        }
        catch
        {
            return null;
        }

        if (response is null ||
            !string.Equals(response.Magic, DiscoveryProtocol.Magic, StringComparison.Ordinal) ||
            response.Version > DiscoveryProtocol.Version)
        {
            return null;
        }

        // Принимаем только ответ на наш запрос.
        return string.Equals(response.Nonce, expectedNonce, StringComparison.Ordinal) ? response : null;
    }
}
