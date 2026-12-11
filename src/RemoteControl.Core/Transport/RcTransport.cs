using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;

namespace RemoteControl.Core.Transport;

public sealed class RcServerListenerOptions
{
    public required X509Certificate2 ServerCertificate { get; init; }

    /// <summary>Корневой УЦ для проверки клиентских сертификатов.</summary>
    public required X509Certificate2 CaCertificate { get; init; }

    /// <summary>IP-адрес прослушивания (по умолчанию все интерфейсы).</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    public int Port { get; init; } = Util.RcPaths.DefaultPort;

    /// <summary>Клиент обязан предъявить сертификат (для режима «только файлы-ключи»).</summary>
    public bool RequireClientCertificate { get; init; } = true;

    public int MaxPendingConnections { get; init; } = 32;

    public int TotalConnectionLimit { get; init; } = 16;
}

/// <summary>Состояние принятого соединения до аутентификации.</summary>
public sealed class RcIncomingConnection : IAsyncDisposable
{
    public required RcConnection Connection { get; init; }
    public required X509Certificate2? ClientCertificate { get; init; }
    public required string RemoteAddress { get; init; }
    public required int RemotePort { get; init; }
    public required SslProtocols Protocol { get; init; }
    public required DateTime ConnectedUtc { get; init; }

    public string Describe() => $"{RemoteAddress}:{RemotePort} [{Protocol}]";

    public async ValueTask DisposeAsync() => await Connection.DisposeAsync().ConfigureAwait(false);
}

/// <summary>
/// TLS-сервер RemoteControl: принимает подключения, выполняет рукопожатие
/// (TLS 1.2/1.3 с клиентским сертификатом) и передаёт готовое соединение обработчику.
/// </summary>
public sealed class RcServerListener : IAsyncDisposable
{
    private readonly RcServerListenerOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<RcIncomingConnection> _connections = new();
    private readonly object _gate = new();

    private TcpListener? _listener;
    private Task? _acceptLoop;
    private int _activeCount;

    public RcServerListener(RcServerListenerOptions options) => _options = options;

    public bool IsListening => _listener is not null;

    public int ActiveConnections => Volatile.Read(ref _activeCount);

    public IPEndPoint? LocalEndpoint => _listener?.LocalEndpoint as IPEndPoint;

    /// <summary>Обработчик нового соединения. Вызывается для каждого клиента.</summary>
    public Func<RcIncomingConnection, Task>? ConnectionHandler { get; set; }

    /// <summary>Запрошен останов сервера (используется обработчиками).</summary>
    public CancellationToken StoppingToken => _cts.Token;

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        var listener = new TcpListener(_options.BindAddress, _options.Port);
        listener.Start(_options.MaxPendingConnections);
        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        Log.Info($"Сервер слушает {_options.BindAddress}:{_options.Port} " +
                 $"(TLS 1.2/1.3, сертификат {CertificateFactory.Thumbprint(_options.ServerCertificate)})",
            nameof(RcServerListener));
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"Ожидание подключения: {ex.Message}", nameof(RcServerListener));
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (Volatile.Read(ref _activeCount) >= _options.TotalConnectionLimit)
            {
                Log.Warn("Отклонено подключение: превышен предел одновременных сеансов.", nameof(RcServerListener));
                client.Dispose();
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
        var address = endpoint?.Address.ToString() ?? "?";
        var port = endpoint?.Port ?? 0;
        SslStream? ssl = null;
        RcIncomingConnection? incoming = null;
        X509Certificate2? clientCertificate = null;
        try
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = 512 * 1024;
            client.SendBufferSize = 512 * 1024;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            var capturedCertificate = (X509Certificate2?)null;

            var sslOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = _options.ServerCertificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        // Клиент без сертификата: решает прикладная политика (вход по паролю).
                        return !_options.RequireClientCertificate;
                    }

                    var certificate2 = certificate as X509Certificate2 ??
                                       X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    capturedCertificate = certificate2;

                    if (!CertificateFactory.ValidateClientChain(certificate2, _options.CaCertificate,
                            out var chainError))
                    {
                        Log.Warn($"Клиент {address}:{port} предъявил недоверенный сертификат: {chainError}",
                            nameof(RcServerListener));
                        return false;
                    }

                    return true;
                },
            };

            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            await ssl.AuthenticateAsServerAsync(sslOptions, handshakeTimeout.Token).ConfigureAwait(false);

            clientCertificate = capturedCertificate ??
                                (ssl.RemoteCertificate is null
                                    ? null
                                    : X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate.GetRawCertData()));

            if (_options.RequireClientCertificate && clientCertificate is null)
            {
                Log.Warn($"Клиент {address}:{port} не предъявил сертификат — соединение отклонено.",
                    nameof(RcServerListener));
                return;
            }

            Interlocked.Increment(ref _activeCount);
            var channel = new MessageChannel(ssl);
            var connection = new RcConnection(channel, "server");
            incoming = new RcIncomingConnection
            {
                Connection = connection,
                ClientCertificate = clientCertificate,
                RemoteAddress = address,
                RemotePort = port,
                Protocol = ssl.SslProtocol,
                ConnectedUtc = DateTime.UtcNow,
            };

            lock (_gate)
            {
                _connections.Add(incoming);
            }

            Log.Info($"Подключение установлено: {incoming.Describe()}" +
                     (clientCertificate is null
                         ? " (без сертификата)"
                         : $" (клиент {CertificateFactory.Thumbprint(clientCertificate)})"),
                nameof(RcServerListener));

            var handler = ConnectionHandler;
            if (handler is not null)
            {
                // Соединение НЕ запускается здесь: обработчик сначала читает ClientHello
                // напрямую из канала, и только потом включает насос приёма сообщений.
                await handler(incoming).ConfigureAwait(false);
            }
            else
            {
                Log.Warn("Нет обработчика подключений — соединение закрывается.", nameof(RcServerListener));
                await connection.CloseAsync(DisconnectCodes.ServerError, "сервер не готов").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // остановка сервера
        }
        catch (AuthenticationException ex)
        {
            Log.Warn($"Ошибка TLS-рукопожатия с {address}:{port}: {ex.Message}", nameof(RcServerListener));
        }
        catch (Exception ex)
        {
            Log.Warn($"Ошибка обслуживания {address}:{port}: {ex.Message}", nameof(RcServerListener));
        }
        finally
        {
            if (incoming is not null)
            {
                lock (_gate)
                {
                    _connections.Remove(incoming);
                }

                Interlocked.Decrement(ref _activeCount);
                await incoming.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                if (ssl is not null)
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                }

                client.Dispose();
            }

            clientCertificate?.Dispose();
            Log.Info($"Соединение {address}:{port} закрыто. Активных: {Volatile.Read(ref _activeCount)}",
                nameof(RcServerListener));
        }
    }

    /// <summary>Принудительно закрыть все соединения (при остановке службы).</summary>
    public async Task CloseAllAsync(string reason)
    {
        List<RcIncomingConnection> snapshot;
        lock (_gate)
        {
            snapshot = _connections.ToList();
        }

        foreach (var connection in snapshot)
        {
            try
            {
                await connection.Connection.CloseAsync(DisconnectCodes.ServerShutdown, reason).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // ignore
        }

        _listener = null;

        if (_acceptLoop is not null)
        {
            try
            {
                await Task.WhenAny(_acceptLoop, Task.Delay(2000)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}

public sealed class RcClientConnectOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = Util.RcPaths.DefaultPort;

    /// <summary>Клиентский сертификат из файла-ключа (может отсутствовать при входе по паролю).</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>Корневой УЦ сервера из файла-ключа.</summary>
    public X509Certificate2? CaCertificate { get; init; }

    /// <summary>Закреплённый отпечаток сертификата сервера (pinning из .rckey).</summary>
    public string? ExpectedServerThumbprint { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

public sealed class RcClientConnection : IAsyncDisposable
{
    public required RcConnection Connection { get; init; }
    public required X509Certificate2? ServerCertificate { get; init; }
    public required SslProtocols Protocol { get; init; }
    public required string RemoteAddress { get; init; }

    public async ValueTask DisposeAsync() => await Connection.DisposeAsync().ConfigureAwait(false);
}

/// <summary>Клиентское подключение к серверу с проверкой сертификата по закреплённому отпечатку.</summary>
public static class RcClientConnector
{
    public static async Task<RcClientConnection> ConnectAsync(RcClientConnectOptions options,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.ConnectTimeout);

        var client = new TcpClient();
        SslStream? ssl = null;
        try
        {
            await client.ConnectAsync(options.Host, options.Port, timeout.Token).ConfigureAwait(false);
            client.NoDelay = true;
            client.ReceiveBufferSize = 512 * 1024;
            client.SendBufferSize = 512 * 1024;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            X509Certificate2? serverCertificate = null;
            var pinError = string.Empty;

            var sslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = options.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        pinError = "Сервер не предъявил сертификат.";
                        return false;
                    }

                    serverCertificate = certificate as X509Certificate2 ??
                                        X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());

                    if (!string.IsNullOrEmpty(options.ExpectedServerThumbprint))
                    {
                        if (!CertificateFactory.ThumbprintEquals(options.ExpectedServerThumbprint,
                                serverCertificate.Thumbprint))
                        {
                            pinError = "Отпечаток сертификата сервера не совпадает с закреплённым в файле-ключе. " +
                                       "Возможна подмена сервера.";
                            return false;
                        }

                        return true;
                    }

                    if (options.CaCertificate is not null)
                    {
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(options.CaCertificate);
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.DisableCertificateDownloads = true;
                        if (chain.Build(serverCertificate))
                        {
                            return true;
                        }

                        pinError = "Сертификат сервера не выдан доверенным УЦ.";
                        return false;
                    }

                    // Первое подключение без файла-ключа: доверяем и запоминаем отпечаток (TOFU).
                    pinError = string.Empty;
                    return true;
                },
            };

            if (options.ClientCertificate is not null)
            {
                sslOptions.ClientCertificates = new X509CertificateCollection { options.ClientCertificate };
            }

            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(options.HandshakeTimeout);
            await ssl.AuthenticateAsClientAsync(sslOptions, handshake.Token).ConfigureAwait(false);

            var channel = new MessageChannel(ssl);
            var connection = new RcConnection(channel, "client");
            connection.Start();

            return new RcClientConnection
            {
                Connection = connection,
                ServerCertificate = serverCertificate,
                Protocol = ssl.SslProtocol,
                RemoteAddress = $"{options.Host}:{options.Port}",
            };
        }
        catch (Exception ex)
        {
            if (ssl is not null)
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
            }

            client.Dispose();
            if (ex is OperationCanceledException)
            {
                throw new TimeoutException($"Не удалось подключиться к {options.Host}:{options.Port} за " +
                                           $"{options.ConnectTimeout.TotalSeconds:0} с.", ex);
            }

            throw;
        }
    }
}
