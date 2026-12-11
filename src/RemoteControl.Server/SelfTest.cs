using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;
using RemoteControl.Core.Video;

namespace RemoteControl.Server;

/// <summary>
/// Самотест: проверяет ключевые подсистемы без участия пользователя —
/// сертификаты и файл-ключ, TLS-рукопожатие с клиентским сертификатом, RPC,
/// JPEG-конвейер, перечисление мониторов/устройств/звука и сеансов.
/// Запуск: RemoteControl.Server.exe --selftest
/// </summary>
public static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static int Run()
    {
        Console.WriteLine("=== RemoteControl: самотест ===");
        Console.WriteLine();

        var checks = new (string Name, Func<bool> Body)[]
        {
            ("Сертификаты: УЦ, сервер, клиент, проверка цепочки", TestCertificates),
            ("Файл-ключ .rckey: упаковка, подпись, защита паролем", TestKeyFile),
            ("TLS 1.2/1.3 + клиентский сертификат + RPC", TestTlsAndRpc),
            ("JPEG-конвейер: кодирование и сборка кадра", TestVideoPipeline),
            ("Мониторы и геометрия экрана", TestScreenInfo),
            ("Устройства ввода: перечисление (только чтение)", TestDevices),
            ("Звуковые устройства WASAPI (только чтение)", TestAudioDevices),
            ("Поиск серверов в сети: UDP-слушатель и широковещательный запрос", TestDiscovery),
            ("Средства защиты: обнаружение и инструкция по исключениям", TestAntivirus),
            ("Сеансы Windows и рабочие столы", TestSessions),
            ("Пароли: PBKDF2 и защита секретов DPAPI", TestPasswords),
        };

        foreach (var (name, body) in checks)
        {
            try
            {
                var ok = body();
                if (ok)
                {
                    _passed++;
                    Console.WriteLine($"  [OK]    {name}");
                }
                else
                {
                    _failed++;
                    Console.WriteLine($"  [ОШИБКА] {name}");
                }
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"  [ИСКЛЮЧЕНИЕ] {name}: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("              " + ex.ToString().Replace("\r\n", "\r\n              "));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Итог: успешно {_passed}, ошибок {_failed}.");
        return _failed == 0 ? 0 : 1;
    }

    private static bool TestCertificates()
    {
        var options = new CertificateOptions { CaKeySizeBits = 2048, LeafKeySizeBits = 2048 };
        using var ca = CertificateFactory.CreateRootAuthority("SelfTest Root CA", options);
        using var server = CertificateFactory.CreateServerCertificate(ca, ["localhost", "127.0.0.1"], options);
        var client = CertificateFactory.CreateClientCertificate(ca, "selftest-client", "Самотест",
            Permissions.Full, options);

        try
        {
            Assert(ca.HasPrivateKey, "у УЦ нет приватного ключа");
            Assert(server.HasPrivateKey, "у сертификата сервера нет приватного ключа");
            Assert(client.Certificate.HasPrivateKey, "у клиентского сертификата нет приватного ключа");

            var chainOk = CertificateFactory.ValidateClientChain(client.Certificate, ca, out var chainError);
            Assert(chainOk, "цепочка клиента не строится: " + chainError);

            var clientId = CertificateFactory.ReadClientId(client.Certificate);
            Assert(clientId == "selftest-client", $"идентификатор клиента в сертификате: «{clientId}»");

            var permissions = CertificateFactory.ReadPermissions(client.Certificate);
            Assert(permissions == Permissions.Full, $"права в сертификате: {permissions}");

            var data = "проверка подписи"u8.ToArray();
            var signature = CertificateFactory.SignData(ca, data);
            Assert(CertificateFactory.VerifySignature(ca, data, signature), "подпись УЦ не проверяется");

            using var foreign = CertificateFactory.CreateSelfSignedServer("Чужой сервер", ["x"]);
            Assert(!CertificateFactory.ValidateClientChain(client.Certificate, foreign, out _),
                "сертификат клиента принят чужим УЦ");
            return true;
        }
        finally
        {
            client.Certificate.Dispose();
        }
    }

    private static bool TestKeyFile()
    {
        var options = new CertificateOptions { CaKeySizeBits = 2048, LeafKeySizeBits = 2048 };
        using var ca = CertificateFactory.CreateRootAuthority("KeyFile CA", options);
        using var server = CertificateFactory.CreateServerCertificate(ca, ["127.0.0.1"], options);
        var client = CertificateFactory.CreateClientCertificate(ca, "key-client", "Оператор", Permissions.Operator,
            options);

        try
        {
            var envelope = KeyFile.Build(ca, client.Certificate, "key-client", "Оператор", Permissions.Operator,
                "192.168.1.10", 7443, "TEST-PC", server, "самотест", DateTimeOffset.UtcNow.AddDays(30));

            var path = Path.Combine(Path.GetTempPath(), "selftest-" + Guid.NewGuid().ToString("N") + ".rckey");
            KeyFile.Save(envelope, path);
            try
            {
                var loaded = KeyFile.Load(path);
                Assert(loaded.KeyId == envelope.KeyId, "ключ не пережил сохранение");
                Assert(!string.IsNullOrEmpty(loaded.SignatureBase64), "нет подписи в файле-ключе");

                // Диагностика: каноническое представление должно совпадать до и после сохранения.
                var canonicalBefore = KeyFile.CanonicalBytes(envelope);
                var canonicalAfter = KeyFile.CanonicalBytes(loaded);
                if (!canonicalBefore.SequenceEqual(canonicalAfter))
                {
                    var textBefore = System.Text.Encoding.UTF8.GetString(canonicalBefore);
                    var textAfter = System.Text.Encoding.UTF8.GetString(canonicalAfter);
                    var index = 0;
                    while (index < Math.Min(textBefore.Length, textAfter.Length) &&
                           textBefore[index] == textAfter[index])
                    {
                        index++;
                    }

                    var from = Math.Max(0, index - 60);
                    Console.WriteLine($"              канонические данные различаются с позиции {index}:");
                    Console.WriteLine($"              до:    …{textBefore.Substring(from, Math.Min(160, textBefore.Length - from))}");
                    Console.WriteLine($"              после: …{textAfter.Substring(from, Math.Min(160, textAfter.Length - from))}");
                }

                using var imported = KeyFile.Open(loaded, string.Empty);
                Assert(imported.SignatureValid, "подпись файла-ключа недействительна");
                Assert(imported.ClientCertificate.Thumbprint == client.Certificate.Thumbprint,
                    "сертификат клиента не совпадает");

                // Проверка защиты паролем.
                var protectedEnvelope = KeyFile.Parse(KeyFile.Serialize(loaded));
                KeyFile.SetClientCertificate(protectedEnvelope, client.Certificate, "secret-pass", ca);
                Assert(!KeyFile.TryOpen(protectedEnvelope, "wrong", out _, out _),
                    "неверный пароль принят");
                Assert(KeyFile.TryOpen(protectedEnvelope, "secret-pass", out var opened, out _) && opened is not null,
                    "верный пароль отвергнут");
                opened?.Dispose();

                // Подмена содержимого должна ломать подпись.
                var tampered = KeyFile.Parse(KeyFile.Serialize(loaded));
                tampered.Permissions = Permissions.Full;
                Assert(!KeyFile.TryOpen(tampered, string.Empty, out var tamperedKey, out _) ||
                       tamperedKey?.SignatureValid == false,
                    "подмена прав не обнаружена");
                tamperedKey?.Dispose();
                return true;
            }
            finally
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // ignore
                }
            }
        }
        finally
        {
            client.Certificate.Dispose();
        }
    }

    private static bool TestTlsAndRpc()
    {
        var options = new CertificateOptions { CaKeySizeBits = 2048, LeafKeySizeBits = 2048 };
        using var ca = CertificateFactory.CreateRootAuthority("TLS CA", options);
        using var serverCertSource = CertificateFactory.CreateServerCertificate(ca, ["127.0.0.1", "localhost"],
            options);
        var clientData = CertificateFactory.CreateClientCertificate(ca, "tls-client", "TLS клиент",
            Permissions.Operator, options);

        // SChannel требует приватный ключ в контейнере хранилища ключей Windows.
        // В ограниченной среде (без доступа к профилю) проверить TLS невозможно — честно пропускаем.
        if (!CertificateFactory.TryProbeKeyStorage(out var storageError))
        {
            Console.WriteLine($"          [пропущено] Хранилище ключей Windows недоступно: {storageError}");
            Console.WriteLine("          TLS проверяется только в обычном сеансе (не в ограниченной среде).");
            clientData.Certificate.Dispose();
            return true;
        }

        using var serverCert = CertificateFactory.LoadPfxForTls(
            CertificateFactory.ExportPfx(serverCertSource, string.Empty), string.Empty);
        using var clientCert = CertificateFactory.LoadPfxForTls(
            CertificateFactory.ExportPfx(clientData.Certificate, string.Empty), string.Empty);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var listener = new Core.Transport.RcServerListener(new Core.Transport.RcServerListenerOptions
            {
                ServerCertificate = serverCert,
                CaCertificate = ca,
                BindAddress = IPAddress.Loopback,
                Port = 0,
                RequireClientCertificate = true,
            });

            var serverSawClientCert = false;
            var serverSawHello = false;
            var closedSignal = new TaskCompletionSource();

            listener.ConnectionHandler = async incoming =>
            {
                try
                {
                    serverSawClientCert = incoming.ClientCertificate is not null;
                    var frame = await incoming.Connection.Channel.ReceiveAsync(cts.Token);
                    if (frame is null || frame.Type != MessageType.ClientHello)
                    {
                        return;
                    }

                    var hello = frame.Deserialize<ClientHelloDto>();
                    serverSawHello = hello is not null && hello.ClientName == "selftest";

                    await incoming.Connection.Channel.SendJsonAsync(MessageType.ServerHello, new ServerHelloDto
                    {
                        Accepted = true,
                        ServerName = "selftest",
                        Permissions = Permissions.Operator,
                    }, cts.Token);

                    incoming.Connection.RequestHandler = (_, method, payload) => Task.FromResult<object?>(
                        new { echo = method, value = payload?.ToString() });
                    incoming.Connection.Start();
                    await incoming.Connection.Channel.ReceiveAsync(cts.Token);
                }
                catch
                {
                    // соединение закрыто
                }
                finally
                {
                    closedSignal.TrySetResult();
                }
            };

            listener.Start();
            var port = listener.LocalEndpoint?.Port ?? 0;
            Assert(port > 0, "сервер не занял порт");

            var client = Core.Transport.RcClientConnector.ConnectAsync(new Core.Transport.RcClientConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                ClientCertificate = clientCert,
                ExpectedServerThumbprint = serverCert.Thumbprint,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            }, cts.Token).GetAwaiter().GetResult();

            Assert(client.Connection.Channel.BaseStream is System.Net.Security.SslStream ssl && ssl.IsEncrypted,
                "соединение не зашифровано");

            client.Connection.SendJsonAsync(MessageType.ClientHello, new ClientHelloDto
            {
                ClientName = "selftest",
                AuthMode = AuthModes.KeyFile,
                ClientId = "tls-client",
            }, cts.Token).GetAwaiter().GetResult();

            var helloFrame = client.Connection.Channel.ReceiveAsync(cts.Token).GetAwaiter().GetResult();
            var response = helloFrame?.Deserialize<ServerHelloDto>();
            Assert(response is { Accepted: true }, "сервер не подтвердил подключение");

            var rpc = client.Connection.RequestAsync("selftest.echo", new { } , cts.Token).GetAwaiter().GetResult();
            Assert(rpc is not null, "RPC-вызов не вернул результат");

            Assert(serverSawClientCert, "сервер не увидел клиентский сертификат");
            Assert(serverSawHello, "сервер не разобрал ClientHello");

            // Проверка закрепления: неверный отпечаток должен ломать рукопожатие.
            var pinRejected = false;
            try
            {
                var bad = Core.Transport.RcClientConnector.ConnectAsync(
                    new Core.Transport.RcClientConnectOptions
                    {
                        Host = "127.0.0.1",
                        Port = port,
                        ClientCertificate = clientCert,
                        ExpectedServerThumbprint = "00" + new string('1', 38),
                        ConnectTimeout = TimeSpan.FromSeconds(8),
                    }, cts.Token).GetAwaiter().GetResult();
            }
            catch
            {
                pinRejected = true;
            }

            Assert(pinRejected, "подключение с неверным закреплённым отпечатком не было отклонено");

            client.Connection.CloseAsync().GetAwaiter().GetResult();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return true;
        }
        finally
        {
            clientData.Certificate.Dispose();
        }
    }

    private static bool TestVideoPipeline()
    {
        using var buffer = new FrameBuffer(320, 200);
        unsafe
        {
            var pixels = (uint*)buffer.Bits;
            for (var i = 0; i < 320 * 200; i++)
            {
                pixels[i] = (uint)(0xFF000000 | ((i % 256) << 16) | (((i / 3) % 256) << 8) | (i % 251));
            }
        }

        using var bitmap = buffer.Wrap();
        var jpeg = JpegEncoder.EncodeRegion(bitmap, new Rectangle(0, 0, 320, 200), 80);
        Assert(jpeg.Length > 1000, $"JPEG слишком короткий: {jpeg.Length} байт");

        // Сборка кадра из «тайлов» так, как это делает клиент.
        var writer = new Core.Util.PooledBufferWriter(1024 * 1024);
        try
        {
            var tiles = new List<EncodedTile>
            {
                new(0, 0, 320, 200, jpeg),
            };

            VideoFramePacket.Encode(writer, 1, VideoFramePacket.VideoFlags.KeyFrame, 0, 0, 320, 200, 320, 200, 1.0,
                tiles);

            using var assembler = new VideoAssembler();
            Assert(assembler.Apply(writer.WrittenMemory.Span), "сборщик не принял кадр");
            Assert(assembler.Width == 320 && assembler.Height == 200, "неверный размер собранного кадра");
            Assert(assembler.Version == 1, "кадр не зарегистрирован как обновление");

            var pixels = assembler.Pixels;
            var nonBlack = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0)
                {
                    nonBlack++;
                }
            }

            Assert(nonBlack > 50_000, $"собранный кадр почти пуст ({nonBlack} пикселей)");
        }
        finally
        {
            writer.Dispose();
        }

        // Детектор изменений: одинаковые кадры — пусто, изменённый — есть области.
        using var left = new FrameBuffer(128, 128);
        using var right = new FrameBuffer(128, 128);
        left.Clear();
        right.Clear();
        var regions = TileDiffer.ComputeDirtyRects(left, right, 32, 16);
        Assert(regions.Count == 0, "детектор нашёл изменения в одинаковых кадрах");

        unsafe
        {
            var pixels = (uint*)right.Bits;
            for (var i = 0; i < 64 * 64; i++)
            {
                pixels[i] = 0xFFFFFFFF;
            }
        }

        regions = TileDiffer.ComputeDirtyRects(left, right, 32, 16);
        Assert(regions.Count is > 0, "детектор не увидел изменения");
        return true;
    }

    private static bool TestScreenInfo()
    {
        var info = ScreenInfoProvider.Query();
        Console.WriteLine($"          Экран: {info.VirtualWidth}x{info.VirtualHeight} @({info.VirtualX},{info.VirtualY}), " +
                          $"мониторов {info.Monitors.Count}, рабочий стол «{info.DesktopName}»");
        foreach (var monitor in info.Monitors)
        {
            Console.WriteLine($"            {monitor}");
        }

        Assert(info.VirtualWidth > 0 && info.VirtualHeight > 0, "не удалось определить размер экрана");
        return true;
    }

    private static bool TestDevices()
    {
        var controller = new Core.Devices.DeviceController();
        var devices = controller.Enumerate();
        Console.WriteLine($"          Найдено устройств ввода: {devices.Count} " +
                          $"(клавиатур {devices.Count(d => d.Kind == "keyboard")}, " +
                          $"мышей {devices.Count(d => d.Kind == "mouse")})");
        foreach (var device in devices.Take(6))
        {
            Console.WriteLine($"            {device.Kind}: {device.Description}" +
                              (device.Disabled ? " (отключено)" : string.Empty));
        }

        // Ничего не меняем — только проверяем, что перечисление работает.
        return true;
    }

    private static bool TestAudioDevices()
    {
        var devices = Core.Audio.AudioDeviceCatalog.Enumerate();
        Console.WriteLine($"          Звуковых устройств: {devices.Count}");
        foreach (var device in devices.Take(6))
        {
            Console.WriteLine($"            {device.Kind}: {device.Name}{(device.IsDefault ? " [по умолчанию]" : string.Empty)}");
        }

        return true;
    }

    /// <summary>
    /// Проверка поиска серверов в сети: слушатель UDP отвечает на широковещательный
    /// запрос, возвращает nonce, отбрасывает мусор и ограничивает частоту ответов.
    /// </summary>
    private static bool TestDiscovery()
    {
        var port = FindFreeUdpPort();
        const string expectedName = "Сервер самотеста";
        const int expectedTcpPort = 7443;

        using var responder = new Core.Discovery.DiscoveryResponder(port, () =>
            new Core.Discovery.DiscoveryResponseDto
            {
                ServerName = expectedName,
                Machine = "SELFTEST",
                Port = expectedTcpPort,
                ServerVersion = "1.0.0-selftest",
                KeyFileAuthAllowed = true,
                PasswordAuthAllowed = true,
                AgentConnected = false,
            });

        Assert(responder.Start(), $"слушатель UDP не запустился на порту {port}");
        Console.WriteLine($"          Слушатель UDP: 0.0.0.0:{port}");

        // 1. Широковещательный поиск так, как его выполняет клиент.
        var options = new Core.Discovery.DiscoveryScanOptions
        {
            Port = port,
            Timeout = TimeSpan.FromMilliseconds(1500),
            Attempts = 2,
            ClientName = "selftest",
        };

        var targets = Core.Discovery.DiscoveryScanner.GetBroadcastTargets();
        Console.WriteLine($"          Адреса рассылки: {string.Join(", ", targets)}");

        var results = Core.Discovery.DiscoveryScanner.ScanAsync(options).GetAwaiter().GetResult();
        Assert(results.Count >= 1, "сервер не найден широковещательным запросом");

        var found = results[0];
        Console.WriteLine($"          Найден: «{found.DisplayName}» {found.AddressText} · {found.Capabilities} " +
                          $"(задержка ~{found.RoundtripMs} мс)");
        Assert(found.Response.ServerName == expectedName, $"имя сервера: «{found.Response.ServerName}»");
        Assert(found.Response.Port == expectedTcpPort, $"TCP-порт сервера: {found.Response.Port}");

        // 2. Сервер обязан вернуть полученный nonce — иначе клиент отбросит ответ.
        using (var raw = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            const string nonce = "selftest-nonce-42";
            var request = Core.Protocol.RcJson.Serialize(new Core.Discovery.DiscoveryRequestDto
            {
                Nonce = nonce,
                ClientName = "raw-selftest",
            });

            raw.Send(request, request.Length, new IPEndPoint(IPAddress.Loopback, port));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var received = raw.ReceiveAsync(timeout.Token).GetAwaiter().GetResult();
            var response = Core.Protocol.RcJson.Deserialize<Core.Discovery.DiscoveryResponseDto>(received.Buffer);
            Assert(response is not null, "ответ не разобран");
            Assert(response!.Nonce == nonce, $"сервер вернул чужой nonce: «{response.Nonce}»");
            Assert(response.Magic == Core.Discovery.DiscoveryProtocol.Magic, "неверная метка протокола");

            // 3. Мусор не должен приводить к ответу.
            var garbage = "не json"u8.ToArray();
            raw.Send(garbage, garbage.Length, new IPEndPoint(IPAddress.Loopback, port));
            using var garbageTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            var gotAnswer = false;
            try
            {
                raw.ReceiveAsync(garbageTimeout.Token).GetAwaiter().GetResult();
                gotAnswer = true;
            }
            catch (OperationCanceledException)
            {
                // ожидаемо: ответа на мусор нет
            }

            Assert(!gotAnswer, "сервер ответил на мусорный датаграмм");

            // 4. Ограничение частоты: пачка запросов должна частично отклоняться.
            var burst = Core.Protocol.RcJson.Serialize(new Core.Discovery.DiscoveryRequestDto { Nonce = "burst" });
            for (var i = 0; i < 12; i++)
            {
                raw.Send(burst, burst.Length, new IPEndPoint(IPAddress.Loopback, port));
            }

            using var burstTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            try
            {
                while (true)
                {
                    raw.ReceiveAsync(burstTimeout.Token).GetAwaiter().GetResult();
                }
            }
            catch (OperationCanceledException)
            {
                // вычитываем до конца окна
            }
        }

        Console.WriteLine($"          Обработано запросов: {responder.RequestsHandled}, " +
                          $"ответов: {responder.ResponsesSent}, отклонено: {responder.RejectedDatagrams}");
        Assert(responder.RejectedDatagrams > 0, "ограничение частоты запросов не сработало");
        Assert(responder.RequestsHandled > 0, "запросы не обработаны");

        responder.Stop();
        Assert(!responder.IsRunning, "слушатель не остановлен");
        return true;
    }

    private static int FindFreeUdpPort()    {
        using var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static bool TestSessions()
    {
        var sessions = Core.Win32.SessionHelper.EnumerateSessions();
        Console.WriteLine($"          Сеансов: {sessions.Count}, активная консоль: " +
                          $"{Core.Win32.SessionHelper.ActiveConsoleSessionId()}");
        foreach (var session in sessions.Take(8))
        {
            Console.WriteLine($"            {session.DisplayName}");
        }

        Console.WriteLine($"          Входной рабочий стол: {Core.Win32.DesktopAccess.QueryInputDesktop()}");
        Console.WriteLine($"          Текущий пользователь: {Core.Win32.SessionHelper.GetCurrentProcessUser()}");
        return sessions.Count > 0;
    }

    /// <summary>
    /// Проверка работы со средствами защиты: опрос Windows Security Center, доступность
    /// управления Microsoft Defender и формирование инструкции по исключениям.
    /// </summary>
    private static bool TestAntivirus()
    {
        var detected = Install.AntivirusSupport.Detect(out var error);

        if (error is not null)
        {
            Console.WriteLine($"          Windows Security Center: {error} (использовано резервное обнаружение)");
        }

        if (detected.Count == 0)
        {
            Console.WriteLine("          Средства защиты не обнаружены ни через Security Center, ни по службам.");
        }
        else
        {
            Console.WriteLine($"          Обнаружено средств защиты: {detected.Count}");
            foreach (var product in detected)
            {
                Console.WriteLine($"            - {product}");
            }
        }

        var defender = Install.AntivirusSupport.IsDefenderManagementAvailable();
        Console.WriteLine($"          Управление Microsoft Defender доступно: {(defender ? "да" : "нет")}");
        if (defender)
        {
            var (paths, processes) = Install.AntivirusSupport.GetDefenderExclusions();
            Console.WriteLine($"          Текущие исключения Defender: папок {paths.Count}, процессов {processes.Count}");
        }

        // Инструкция формируется всегда и должна содержать ключевые пункты.
        var guide = Install.AntivirusSupport.BuildGuide(detected, InstallRootForTest, DataRootForTest);
        Assert(guide.Contains("RemoteControl.Server.exe", StringComparison.Ordinal),
            "в инструкции нет исключаемого процесса");
        Assert(guide.Contains("доверенн", StringComparison.OrdinalIgnoreCase) ||
               guide.Contains("Trusted", StringComparison.OrdinalIgnoreCase),
            "в инструкции нет раздела о доверенных приложениях");
        Assert(guide.Contains(DataRootForTest, StringComparison.Ordinal),
            "в инструкции нет каталога данных");

        // Инструкция должна записываться на диск.
        var directory = Path.Combine(Path.GetTempPath(), "rc-antivirus-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Install.AntivirusSupport.WriteGuideFile(directory, guide, out var writeError);
            Assert(path.Length > 0 && File.Exists(path), "инструкция не записана: " + writeError);
            Assert(new FileInfo(path).Length > 500, "файл инструкции подозрительно мал");
            Console.WriteLine($"          Инструкция по исключениям: {Path.GetFileName(path)} " +
                              $"({new FileInfo(path).Length} байт, продуктов учтено {detected.Count})");
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch
            {
                // временный каталог
            }
        }

        return true;
    }

    private const string InstallRootForTest = @"C:\Program Files\RemoteControl";
    private const string DataRootForTest = @"C:\ProgramData\RemoteControl";

    private static bool TestPasswords()
    {
        var hash = PasswordHasher.Hash("Сложный пароль 123!");
        Assert(PasswordHasher.Verify("Сложный пароль 123!", hash), "верный пароль отвергнут");
        Assert(!PasswordHasher.Verify("неверный", hash), "неверный пароль принят");

        var secret = System.Text.Encoding.UTF8.GetBytes("секрет RemoteControl");
        var protectedData = Dpapi.Protect(secret, machineScope: true);
        Assert(!protectedData.SequenceEqual(secret), "DPAPI не зашифровал данные");
        Assert(Dpapi.TryUnprotect(protectedData, out var plain, machineScope: true) && plain.SequenceEqual(secret),
            "DPAPI не расшифровал данные");

        var policy = AuthPolicy.CreateDefault();
        Assert(policy.InitialAdminPassword is not null, "пароль администратора не создан");
        var result = policy.Authenticate(new ClientHelloDto
        {
            AuthMode = AuthModes.Password,
            UserName = "admin",
            Password = policy.InitialAdminPassword,
        }, null, 0);

        Assert(result.Success, $"вход по паролю не работает: {result.Error}");
        return true;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
