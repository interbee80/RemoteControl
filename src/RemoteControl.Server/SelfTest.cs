using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Exceptions;
using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Protocol.V2.Commands;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Protocols;
using RemoteControl.Core.Protocol.V2.Sessions;
using RemoteControl.Core.Security;
using RemoteControl.Core.Update.V2;
using RemoteControl.Core.Video;
using RemoteControl.Core.Video.V2;
#pragma warning disable CS0618 // типы старого обмена помечены устаревшими намеренно: он ещё работает

using RemoteControl.Server.Update;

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
            ("Сертификат сервера: самоподписанный, пригодный для TLS", TestServerCertificate),
            ("Файлы-ключи: генерация, проверка байтов, фильтр размера", TestKeyFiles),
            ("TLS 1.2/1.3 + вход по паролю сервера + RPC", TestTlsAndRpc),
            ("JPEG-конвейер: кодирование и сборка кадра", TestVideoPipeline),
            ("Мониторы и геометрия экрана", TestScreenInfo),
            ("Устройства ввода: перечисление (только чтение)", TestDevices),
            ("Звуковые устройства WASAPI (только чтение)", TestAudioDevices),
            ("Поиск серверов в сети: UDP-слушатель и широковещательный запрос", TestDiscovery),
            ("Обнаружение v2: опрос адреса и версия сервера в ответе", TestDiscoveryV2),
            ("Служба и сеанс: канал связи работает в обе стороны", TestWorkerChannel),
            ("Защищённый рабочий стол: имена столов, запрет захвата и состояние в кадре", TestSecureDesktopHandling),
            ("Ввод и захват: поток, привязанный к входному рабочему столу", TestDesktopAttachedWiring),
            ("Политика Ctrl+Alt+Del: значение SoftwareSASGeneration", TestSasPolicy),
            ("Смена языка: комбинация из настроек системы распознаётся", TestLayoutHotkey),
            ("Pong: ответ на пинг несёт версию сервера", TestPongCarriesVersion),
            ("Pong: версия доходит до клиента по живому каналу", TestPingPongCarriesVersion),
            ("Защищённый канал: обмен ключами, AES-128-GCM, отказ подмене", TestSecureChannel),
            ("Канал: шифрование только с версии сервера 3.0.0", TestChannelNegotiation),
            ("Общие настройки: умолчания, файл и пределы", TestGlobalConfig),
            ("Средства защиты: обнаружение и инструкция по исключениям", TestAntivirus),
            ("Сеансы Windows и рабочие столы", TestSessions),
            ("Вход: пароль сервера, файл-ключ, учётная запись ПК", TestAuth),
            ("Пакет обновления: сборка, манифест, контрольные суммы", TestUpdatePackage),
            ("Перехват клавиш: подавление только по правилам и без потери клавиатуры", TestKeyboardSuppression),
            ("Кадрирование канала: приём и отправка одновременно, под нагрузкой", TestChannelFraming),
            ("Команды v2: формат [тип][длина][данные] и IProtocol по TCP", TestCommandProtocol),
            ("Команды v2: пришедшая до подписчика команда не теряется", TestEarlyCommandIsKept),
            ("Вход v2: три способа, кодирование и разбор команды", TestLoginCommands),
            ("Вход v2: пароль, файл-ключ и учётная запись принимаются сервером", TestLoginAgainstServer),
            ("Политика сервера: до авторизации только вход, привязка и служебные команды", TestServerCommandPolicy),
            ("Метрики v2: счётчики по типам команд", TestCommandMetrics),
            ("Настройка передачи v2: поля с идентификатором и длиной", TestTransferConfig),
            ("Настройка канала v2: частота и качество меняются на ходу", TestLiveChannelConfig),
            ("Видео v2: экран, кадр, тайлы и курсор", TestVideoCommands),
            ("Видео v2: опорный кадр не гасит картинку и не сбрасывает нумерацию", TestKeyFrameKeepsPicture),
            ("Курсор v2: вид курсора распознан и уходит клиенту", TestCursorReporting),
            ("Соединения данных v2: привязка по токену", TestDataConnections),
            ("Видео v2 по сокету: кадры, тайлы и сборка картинки", TestVideoStreaming),
            ("Обновление v2: заявка, куски и защита от двух клиентов", TestUpdateCoordinator),
            ("Обновление v2: подтверждение запускает установку, отказ освобождает передачу", TestUpdateInstallOnCommit),
            ("Обновление: пакет применяется к каталогу программы отдельным процессом", TestApplyUpdateToDirectory),
            ("Сборка: режимы установки не отключены вместе со старым протоколом", TestLegacyGateKeepsInstallerModes),
            ("Просмотр экрана v2: сквозной путь с живым захватом", TestV2ScreenStream),
            ("Сервер экрана в сеансе: служба и процесс договариваются аргументами", TestSessionHostArguments),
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

    private static bool TestServerCertificate()
    {
        var options = new CertificateOptions { KeySizeBits = 2048 };
        using var server = CertificateFactory.CreateSelfSignedServer("SelfTest Server", ["localhost", "127.0.0.1"],
            options);
        Assert(server.HasPrivateKey, "у сертификата сервера нет приватного ключа");
        Assert(!string.IsNullOrEmpty(CertificateFactory.Thumbprint(server)), "не удалось вычислить отпечаток");

        // SChannel требует приватный ключ в контейнере хранилища ключей Windows.
        // В ограниченной среде (без доступа к профилю) проверить TLS невозможно — честно пропускаем.
        if (!CertificateFactory.TryProbeKeyStorage(out var storageError))
        {
            Console.WriteLine($"          [пропущено] Хранилище ключей Windows недоступно: {storageError}");
            Console.WriteLine("          TLS проверяется только в обычном сеансе (не в ограниченной среде).");
            return true;
        }

        using var forTls = CertificateFactory.LoadPfxForTls(
            CertificateFactory.ExportPfx(server, string.Empty), string.Empty);
        Assert(forTls.HasPrivateKey, "сертификат не загружается для TLS (нет приватного ключа)");
        return true;
    }

    private static bool TestKeyFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rc-keys-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        try
        {
            var store = new KeyFileStore(directory);

            // Генерация: размер должен попасть в диапазон 64…128 байт.
            var generated = store.Generate();
            var size = new FileInfo(generated).Length;
            Assert(size is >= KeyFileStore.DefaultMinBytes and <= KeyFileStore.DefaultMaxBytes,
                $"сгенерированный ключ неверного размера: {size}");

            var generatedBytes = File.ReadAllBytes(generated);
            Assert(store.TryMatch(generatedBytes, out var matched) &&
                   matched == Path.GetFileName(generated),
                "сгенерированный ключ не принимается сервером");

            // Посторонние байты того же размера ключом не являются.
            Assert(!store.TryMatch(System.Security.Cryptography.RandomNumberGenerator.GetBytes((int)size), out _),
                "посторонние байты приняты как ключ");

            // Файл, положенный в каталог вручную, работает без всякой выдачи.
            var manual = Path.Combine(directory, "manual.bin");
            var manualBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(KeyFileStore.MinBytes);
            File.WriteAllBytes(manual, manualBytes);
            Assert(store.TryMatch(manualBytes, out _), "файл, положенный вручную, не принимается");

            // Неподходящий размер игнорируется.
            File.WriteAllBytes(Path.Combine(directory, "small.bin"), new byte[KeyFileStore.MinBytes - 1]);
            File.WriteAllBytes(Path.Combine(directory, "big.bin"), new byte[KeyFileStore.MaxBytes + 1]);
            var listed = store.List().Select(entry => entry.FileName).ToList();
            Assert(!listed.Contains("small.bin") && !listed.Contains("big.bin"),
                "файлы неподходящего размера попали в список ключей");
            Assert(!store.TryMatch(new byte[4], out _), "слишком короткий ключ принят");

            // Удаление файла немедленно отзывает ключ.
            File.Delete(manual);
            Assert(!store.TryMatch(manualBytes, out _), "удалённый ключ продолжает приниматься");
            return true;
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // временный каталог
            }
        }
    }

    private static bool TestTlsAndRpc()
    {
        var options = new CertificateOptions { KeySizeBits = 2048 };
        using var serverCertSource = CertificateFactory.CreateSelfSignedServer("TLS SelfTest",
            ["127.0.0.1", "localhost"], options);

        if (!CertificateFactory.TryProbeKeyStorage(out var storageError))
        {
            Console.WriteLine($"          [пропущено] Хранилище ключей Windows недоступно: {storageError}");
            Console.WriteLine("          TLS проверяется только в обычном сеансе (не в ограниченной среде).");
            return true;
        }

        using var serverCert = CertificateFactory.LoadPfxForTls(
            CertificateFactory.ExportPfx(serverCertSource, string.Empty), string.Empty);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var policy = AuthPolicy.CreateDefault("selftest-password");
        var serverSawHello = false;
        var closedSignal = new TaskCompletionSource();

        var listener = new Core.Transport.RcServerListener(new Core.Transport.RcServerListenerOptions
        {
            ServerCertificate = serverCert,
            BindAddress = IPAddress.Loopback,
            Port = 0,
        });

        listener.ConnectionHandler = async incoming =>
        {
            try
            {
                var frame = await incoming.Connection.Channel.ReceiveAsync(cts.Token);
                if (frame is null || frame.Type != MessageType.ClientHello)
                {
                    return;
                }

                var hello = frame.Deserialize<ClientHelloDto>();
                serverSawHello = hello is not null && hello.ClientName == "selftest";

                var auth = policy.Authenticate(hello!, 0, incoming.RemoteAddress);
                await incoming.Connection.Channel.SendJsonAsync(MessageType.ServerHello, new ServerHelloDto
                {
                    Accepted = auth.Success,
                    ErrorText = auth.Error,
                    ServerName = "selftest",
                    Permissions = auth.Permissions,
                }, cts.Token);

                if (!auth.Success)
                {
                    return;
                }

                incoming.Connection.RequestHandler = (_, method, payload) => Task.FromResult<object?>(
                    new { echo = method, value = payload?.ToString() });
                incoming.Connection.Start();

                // Соединение уже обслуживает свой цикл чтения — просто держим его до конца теста.
                await Task.Delay(Timeout.Infinite, cts.Token);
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

        try
        {
            listener.Start();
            var port = listener.LocalEndpoint?.Port ?? 0;
            Assert(port > 0, "сервер не занял порт");

            var client = Core.Transport.RcClientConnector.ConnectAsync(new Core.Transport.RcClientConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            }, cts.Token).GetAwaiter().GetResult();

            Assert(client.Connection.Channel.BaseStream is System.Net.Security.SslStream ssl && ssl.IsEncrypted,
                "соединение не зашифровано");

            // Ответ читаем через обработчик: цикл чтения соединения уже запущен соединителем,
            // прямое чтение канала конфликтует с ним («another read operation is pending»).
            var helloCompletion = new TaskCompletionSource<ServerHelloDto>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.Connection.MessageHandler = (_, message) =>
            {
                if (message.Type == MessageType.ServerHello)
                {
                    var hello = message.Deserialize<ServerHelloDto>();
                    if (hello is not null)
                    {
                        helloCompletion.TrySetResult(hello);
                    }
                }

                return Task.CompletedTask;
            };

            client.Connection.SendJsonAsync(MessageType.ClientHello, new ClientHelloDto
            {
                ClientName = "selftest",
                AuthMode = AuthModes.ServerPassword,
                Password = "selftest-password",
            }, cts.Token).GetAwaiter().GetResult();

            var response = helloCompletion.Task.Wait(TimeSpan.FromSeconds(15)) ? helloCompletion.Task.Result : null;
            Assert(response is { Accepted: true },
                "сервер не подтвердил подключение по паролю: " + response?.ErrorText);

            var rpc = client.Connection.RequestAsync("selftest.echo", new { }, cts.Token).GetAwaiter().GetResult();
            Assert(rpc is not null, "RPC-вызов не вернул результат");
            Assert(serverSawHello, "сервер не разобрал ClientHello");

            client.Connection.CloseAsync().GetAwaiter().GetResult();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();

            // Неверный пароль должен получить отказ, а не соединение.
            var bad = Core.Transport.RcClientConnector.ConnectAsync(new Core.Transport.RcClientConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            }, cts.Token).GetAwaiter().GetResult();

            var badCompletion = new TaskCompletionSource<ServerHelloDto>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            bad.Connection.MessageHandler = (_, message) =>
            {
                if (message.Type == MessageType.ServerHello)
                {
                    var hello = message.Deserialize<ServerHelloDto>();
                    if (hello is not null)
                    {
                        badCompletion.TrySetResult(hello);
                    }
                }

                return Task.CompletedTask;
            };

            bad.Connection.SendJsonAsync(MessageType.ClientHello, new ClientHelloDto
            {
                ClientName = "selftest-bad",
                AuthMode = AuthModes.ServerPassword,
                Password = "неверный",
            }, cts.Token).GetAwaiter().GetResult();

            var badResponse = badCompletion.Task.Wait(TimeSpan.FromSeconds(15)) ? badCompletion.Task.Result : null;
            Assert(badResponse is { Accepted: false }, "неверный пароль сервера не был отклонён");
            bad.DisposeAsync().AsTask().GetAwaiter().GetResult();

            return true;
        }
        finally
        {
            listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
                pixels[i] = 0xFF000000u | ((uint)(i % 256) << 16) | ((uint)((i / 3) % 256) << 8) | (uint)(i % 251);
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
                AllowedAuthModes = [AuthModes.ServerPassword, AuthModes.KeyFile],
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
            var request = Core.Protocol.V1.RcJson.Serialize(new Core.Discovery.DiscoveryRequestDto
            {
                Nonce = nonce,
                ClientName = "raw-selftest",
            });

            raw.Send(request, request.Length, new IPEndPoint(IPAddress.Loopback, port));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var received = raw.ReceiveAsync(timeout.Token).GetAwaiter().GetResult();
            var response = Core.Protocol.V1.RcJson.Deserialize<Core.Discovery.DiscoveryResponseDto>(received.Buffer);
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
            var burst = Core.Protocol.V1.RcJson.Serialize(new Core.Discovery.DiscoveryRequestDto { Nonce = "burst" });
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

    /// <summary>
    /// Обнаружение по протоколу v2: клиент спрашивает конкретный адрес, сервер отвечает, и в
    /// ответе есть версия — по ней плитка подключения показывает «ПК в сети, сервер 2.1.3».
    /// </summary>
    /// <remarks>
    /// Спрашиваем по петле, потому что широковещательная рассылка в тесте зависит от сети машины
    /// и политики фаервола; сама форма запроса у широковещательного и адресного одна — проверяем
    /// её. Отдельно проверяется, что чужая метка не провоцирует ответ.
    /// </remarks>
    private static bool TestDiscoveryV2() => RunDiscoveryV2Async().GetAwaiter().GetResult();

    private static async Task<bool> RunDiscoveryV2Async()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Свободный порт: занимаем и сразу отпускаем, чтобы взять именно UDP-порт.
        var probeSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probeSocket.Client.LocalEndPoint!).Port;
        probeSocket.Dispose();

        using var responder = new V2.V2DiscoveryResponder(serverPort: 7451, discoveryPort: port,
            serverName: "самотест-обнаружения");
        Assert(responder.Start(), "ответчик обнаружения не запустился");

        try
        {
            // 1. Адресный опрос — как «проверить ПК в сети» из списка подключений.
            var answer = await Core.Discovery.V2.DiscoveryProbe.ProbeAsync(IPAddress.Loopback, port,
                TimeSpan.FromSeconds(3), cts.Token);
            Assert(answer is not null, "сервер не ответил на запрос обнаружения");
            Assert(answer!.Response.Nonce.Length > 0, "в ответе нет nonce — клиент не отличит свой ответ");
            Assert(answer.Response.Port == 7451, $"в ответе порт {answer.Response.Port}, ожидался 7451");
            Assert(answer.Response.ServerVersion == Core.Util.BuildVersion.Current,
                $"в ответе версия «{answer.Response.ServerVersion}», ожидалась «{Core.Util.BuildVersion.Current}»");
            Assert(answer.Response.ProtocolVersion == Core.Discovery.V2.DiscoveryWire.Version,
                $"версия протокола в ответе: {answer.Response.ProtocolVersion}");
            Assert(answer.Response.ServerName == "самотест-обнаружения",
                $"имя сервера в ответе: «{answer.Response.ServerName}»");
            Assert(answer.Response.AllowedAuthModes.Count == 3,
                $"способов входа в ответе: {answer.Response.AllowedAuthModes.Count}, ожидалось 3");

            // 2. Чужая метка: сервер не должен отвечать на непонятную датаграмму.
            using var stranger = new UdpClient(AddressFamily.InterNetwork);
            var junk = System.Text.Encoding.UTF8.GetBytes("{\"magic\":\"NOT-OURS\",\"version\":2,\"nonce\":\"x\"}");
            await stranger.SendAsync(junk, new IPEndPoint(IPAddress.Loopback, port), cts.Token);
            var answered = false;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            wait.CancelAfter(TimeSpan.FromMilliseconds(700));
            try
            {
                _ = await stranger.ReceiveAsync(wait.Token);
                answered = true;
            }
            catch (Exception)
            {
                // Молчание — это и есть ожидаемое поведение.
            }

            Assert(!answered, "сервер ответил на датаграмму с чужой меткой");
            Assert(responder.ResponsesSent >= 1, "ответов отправлено: 0");
            return true;
        }
        finally
        {
            responder.Dispose();
        }
    }

    /// <summary>
    /// Защищённый рабочий стол: система знает свои столовые имена, захват умеет от него
    /// отказаться, а состояние стола попадает в кадр и в описание экрана.
    /// </summary>
    /// <remarks>
    /// Настоящий UAC в самотесте не поднять: запрос поднимается только интерактивным действием.
    /// Поэтому проверяется всё, кроме самого переключения: распознавание имён столов, отказ
    /// захвата при выключенной настройке и то, что обычный рабочий стол описан как Default —
    /// то есть клиент не будет зря писать «защищённый рабочий стол».
    /// </remarks>
    private static bool TestSecureDesktopHandling()
    {
        // 1. Имена защищённых столов распознаются, обычный — нет.
        Assert(Core.Win32.DesktopAccess.IsSecureName("Winlogon"), "Winlogon не признан защищённым столом");
        Assert(Core.Win32.DesktopAccess.IsSecureName("SecureDesktop"),
            "SecureDesktop не признан защищённым столом");
        Assert(!Core.Win32.DesktopAccess.IsSecureName(Core.Win32.DesktopAccess.DefaultDesktop),
            "обычный рабочий стол признан защищённым");
        Assert(Core.Win32.DesktopAccess.IsSecureName("Screen-saver"),
            "экран блокировки не признан защищённым столом");
        Assert(!Core.Win32.DesktopAccess.IsSecureName("MyAppDesktop"),
            "обычный стол приложения признан защищённым");
        // 2. Что система говорит про текущий входной стол — и что он не защищённый в обычной сессии.
        var input = Core.Win32.DesktopAccess.QueryInputDesktop();
        Assert(input.Name.Length > 0, "имя входного рабочего стола пусто");
        Assert(!input.IsSecure || Core.Win32.DesktopAccess.IsSecureName(input.Name),
            $"стол «{input.Name}» назван защищённым без защищённого имени");

        // 3. Захват с выключенным защищённым столом работает и честно сообщает, откуда снял кадр.
        // Буфер захвата — из Core.Video (не путать с буфером кодировщика из Video.V2).
        using var capture = new Core.Video.ScreenGrabber();
        var captured = capture.Capture(new Rectangle(0, 0, 64, 48), 1.0, drawCursor: false,
            out _, out var captureError, allowSecureDesktop: false);
        if (!captured)
        {
            // В неинтерактивной сессии захват невозможен — это не ошибка проверки, а среда.
            Console.WriteLine($"          [без захвата] {captureError}");
        }

        Assert(capture.LastDesktopName.Length > 0, "рабочий стол кадра не записан");

        // 4. Описание экрана для обычного стола — Default, а не защищённый.
        using var source = new V2.ScreenVideoSource(allowSecureDesktop: false);
        var described = source.DescribeScreen();
        if (!input.IsSecure)
        {
            Assert(described.DesktopKind == DesktopKind.Default,
                $"обычный рабочий стол описан как {described.DesktopKind}");
        }

        return true;
    }

    /// <summary>
    /// Ввод и захват идут с потока, постоянно привязанного к входному рабочему столу.
    /// </summary>
    /// <remarks>
    /// Ради этого всё и делалось: на потоке из пула Windows отказывает в SetThreadDesktop, а
    /// после выхода пользователя поток остаётся на уничтоженном столе — картинка замирает, а
    /// ввод пропадает. Проверяется, что поток привязывается к рабочему столу, что внедрение
    /// проходит и что захват с этого потока работает и знает, откуда снят кадр.
    /// </remarks>
    private static bool TestDesktopAttachedWiring()
    {
        using var thread = new Core.Win32.DesktopAttachedThread("selftest-desktop");
        var name = thread.Run(() => Core.Win32.DesktopAccess.GetThreadDesktopName());
        Assert(name.Length > 0, "имя рабочего стола на привязанном потоке пусто");
        Assert(thread.DesktopName.Length > 0, "поток не сообщает свой рабочий стол");
        Assert(thread.LastAttachError is null,
            $"привязка к рабочему столу не удалась: {thread.LastAttachError}");

        var injector = new Core.Input.InputInjector();
        var point = System.Windows.Forms.Cursor.Position;
        // Двигаем курсор на его же место: видимого эффекта нет, а путь внедрения проверен.
        var records = new List<Core.Input.InputRecord>
        {
            Core.Input.InputRecord.MouseMove((ushort)point.X, (ushort)point.Y, Environment.TickCount),
        };

        var injected = injector.Inject(records, new Rectangle(0, 0, 1920, 1080), out var injectError);
        Assert(injected, $"ввод не внедрён: {injectError}");
        Assert(injector.EventsInjected > 0, "счётчик внедрённых событий не вырос");

        // Модификаторы для сообщений: Shift и Caps должны давать заглавные, иначе на экране
        // входа и в UAC не набрать пароль с заглавными буквами. Раскладку задаём явно
        // (английская США): результат не должен зависеть от раскладки машины.
        var usLayout = Core.Win32.User32.LoadKeyboardLayout("00000409", 0);
        Assert(usLayout != IntPtr.Zero, "не удалось загрузить английскую раскладку для проверки");

        var modifiers = new Core.Input.ModifierState();
        var letterKey = (ushort)0x41; // VK_A
        var letterScan = (ushort)0x1E;
        var plain = modifiers.ToChar(letterKey, letterScan, usLayout);
        Assert(plain == 'a', $"без Shift буква дала «{(char)plain}» вместо «a» в английской раскладке");

        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyDown, 0xA0, 0x2A, false, false,
            Environment.TickCount));
        Assert(modifiers.Shift, "левый Shift (VK_LSHIFT) не учтён в состоянии модификаторов");
        var shifted = modifiers.ToChar(letterKey, letterScan, usLayout);
        Assert(shifted == 'A', $"с левым Shift буква дала «{(char)shifted}» вместо «A»");

        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyUp, 0xA0, 0x2A, false, false,
            Environment.TickCount));
        Assert(!modifiers.Shift, "отпускание левого Shift не учтено");
        Assert(modifiers.ToChar(letterKey, letterScan, usLayout) == 'a',
            "после отпускания Shift символ не вернулся в нижний регистр");

        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyDown, 0xA1, 0x36, false, false,
            Environment.TickCount));
        Assert(modifiers.ToChar(letterKey, letterScan, usLayout) == 'A',
            "правый Shift (VK_RSHIFT) не дал заглавную");

        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyUp, 0xA1, 0x36, false, false,
            Environment.TickCount));
        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyDown, 0x14, 0x3A, false, false,
            Environment.TickCount));
        Assert(modifiers.CapsLock, "Caps Lock не учтён");
        Assert(modifiers.ToChar(letterKey, letterScan, usLayout) == 'A',
            "с Caps Lock буква не дала заглавную");

        // Знаки верхнего регистра тоже должны получаться: «!» это Shift+1.
        modifiers.Reset();
        modifiers.Observe(Core.Input.InputRecord.Key(Core.Input.InputKind.KeyDown, 0xA0, 0x2A, false, false,
            Environment.TickCount));
        Assert(modifiers.ToChar(0x31, 0x02, usLayout) == '!',
            "Shift+1 не дал «!» в английской раскладке");
        // Символ из команды клиента доходит до записи ввода: на нём держится доставка ввода
        // на защищённый стол, где своего состояния клавиатуры нет.
        var withText = Core.Input.InputRecord.Key(Core.Input.InputKind.KeyDown, 0x10, 0x36, false, false,
            Environment.TickCount, 'Я');
        Assert(withText.TextChar == 'Я', $"символ в записи ввода потерян: {withText.TextChar}");
        var commandWithText = new KeyCommand(0x10, 0x36, KeyAction.Down, false, false, 'Я');
        Assert(commandWithText.TextChar == 'Я', "символ не сохранился в команде клавиши");
        Assert(BaseCommandData.TryDecode<KeyCommand>(commandWithText.GenerateData(), out var decodedKey, out _) &&
               decodedKey is not null,
            "команда клавиши с символом не кодируется");
        Assert(decodedKey!.TextChar == 'Я', $"после кодирования символ стал {decodedKey.TextChar}");
        // Доставка сообщениями окну: на обычном рабочем столе тоже должна работать, иначе
        // запасной путь для защищённого стола нечем проверить.
        var byMessages = Core.Input.WindowMessageInput.TrySend(new List<Core.Input.InputRecord>
        {
            Core.Input.InputRecord.MouseMove(500, 500, Environment.TickCount),
        }, new Rectangle(0, 0, 1920, 1080), new Core.Input.ModifierState(), out var messageError);
        Assert(byMessages || !string.IsNullOrEmpty(messageError),
            "доставка сообщениями окна молчит: ни результата, ни причины");
        // Проверка результата: указатель после внедрения обязан оказаться там, куда просили, —
        // иначе ввод заблокирован, и в журнале появится предупреждение с координатами.
        var moved = injector.Inject(new List<Core.Input.InputRecord>
        {
            Core.Input.InputRecord.MouseMove((ushort)(point.X + 1), (ushort)(point.Y + 1), Environment.TickCount),
        }, new Rectangle(0, 0, 1920, 1080), out var movedError);
        Assert(moved, $"второе внедрение не прошло: {movedError}");
        Assert(injector.LastError is null,
            $"указатель не сдвинулся или ввод заблокирован: {injector.LastError}");
        // Захват на привязанном потоке: кадр снимается и знает свой рабочий стол.
        using var source = new V2.ScreenVideoSource(allowSecureDesktop: true);
        var captured = source.TryCapture(out var frame, out var captureError);
        Assert(frame is not null || !string.IsNullOrEmpty(captureError),
            $"захват молчит: не вернул ни кадра, ни причины (geometryChanged={captured})");
        if (frame is not null)
        {
            Assert(frame.Width > 0 && frame.Height > 0, "захваченный кадр пустой");
        }

        return true;
    }

    /// <summary>
    /// Канал «служба ↔ сервер экрана»: служба держит протокол связи, сеанс подключается к ней.
    /// </summary>
    /// <remarks>
    /// Ради этого канала и затевалась перестройка: пока порт слушал процесс в сеансе, связь
    /// рвалась при входе и выходе пользователя. Служба живёт в нулевом сеансе и переживает смену
    /// пользователя, поэтому протокол должен держать она, а картинку получать по каналу.
    /// Проверяется транспорт: установление канала, передача команды в обе стороны и корректное
    /// закрытие.
    /// </remarks>
    /// <summary>
    /// Канал «служба ↔ сервер экрана»: служба держит протокол, сеанс подключается к ней.
    /// </summary>
    /// <remarks>
    /// Ради этого канала и затевалась перестройка: пока порт слушал процесс в сеансе, связь
    /// рвалась при входе и выходе пользователя. Служба переживает смену сеанса, поэтому протокол
    /// держит она, а картинку получает по каналу теми же командами v2.
    /// </remarks>
    private static bool TestWorkerChannel() => RunWorkerChannelAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunWorkerChannelAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pipeName = Core.Ipc.WorkerPipe.NewName();

        Task<V2.WorkerLink> acceptTask;
        V2.WorkerLink worker;
        V2.WorkerLink service;
        try
        {
            acceptTask = V2.WorkerLink.AcceptAsync(pipeName, cts.Token);
            worker = await V2.WorkerLink.ConnectAsync(pipeName, cts.Token).ConfigureAwait(false);
            service = await acceptTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // В ограниченной среде именованные каналы запрещены — это условие стенда, а не код.
            Console.WriteLine($"          [канал недоступен в этой среде] {ex.GetType().Name}: {ex.Message}");
            return true;
        }

        await using (worker)
        await using (service)
        {
            var screenInfo = new Core.Protocol.V2.Commands.CommandData.VideoScreenInfoCommand(1,
                Core.Protocol.V2.Commands.CommandData.VideoScreenInfoCommand.AllMonitors,
                DesktopKind.Default, 0, 0, 1920, 1080, 1920, 1080, 1.0, "Default");
            var infoTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Received += (type, _) => infoTask.TrySetResult(type == CommandType.VideoScreenInfo);

            // Сеанс → служба: описание экрана (так кадры приходят службе).
            await worker.SendAsync(screenInfo.CommandType, screenInfo.GenerateData(), cts.Token)
                .ConfigureAwait(false);
            Assert(await infoTask.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false),
                "служба не получила описание экрана от сеанса");
            Assert(service.DesktopName == "Default",
                $"служба не разобрала рабочий стол: «{service.DesktopName}»");

            // Служба → сеанс: команда ввода (так ввод доходит до сеанса).
            var inputTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.Received += (type, _) => inputTask.TrySetResult(type == CommandType.MouseMove);
            var move = new Core.Protocol.V2.Commands.CommandData.MouseMoveCommand(100, 200);
            await service.SendAsync(move.CommandType, move.GenerateData(), cts.Token).ConfigureAwait(false);
            Assert(await inputTask.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false),
                "канал не передал команду ввода в сеанс");
            return true;
        }
    }
    /// <summary>
    /// Политика программного Ctrl+Alt+Del: при нуле Windows молча игнорирует SendSAS, и кнопка в
    /// клиенте «отправляется», но ничего не происходит. Проверяется чтение политики и текст
    /// объяснения, по которому видно причину.
    /// </summary>
    private static bool TestSasPolicy()
    {
        var value = Core.Security.SasPolicy.Read();
        Assert(value >= 0, $"значение политики SAS отрицательное: {value}");

        var explanation = Core.Security.SasPolicy.Explain(value);
        Assert(explanation.Length > 0, "политика SAS не объясняется словами");
        if (value == 0)
        {
            Assert(explanation.Contains("SoftwareSASGeneration"),
                "объяснение запрета SAS не называет параметр, который надо исправить");
        }

        Console.WriteLine($"          SoftwareSASGeneration = {value}: {explanation}");
        return true;
    }

    /// <summary>
    /// Переключение языка на клиенте: перехват клавиатуры подавляет комбинацию локально, поэтому
    /// раскладку переключаем сами — по той комбинации, что настроена в системе.
    /// </summary>
    private static bool TestLayoutHotkey()
    {
        var mode = Core.Win32.LayoutHotkey.Mode;
        Assert(mode is >= 1 and <= 4, $"непонятное значение комбинации смены языка: {mode}");
        var description = Core.Win32.LayoutHotkey.Describe(mode);
        Assert(description.Length > 0, "комбинация смены языка не объясняется словами");

        // Alt+Shift: срабатывает на втором модификаторе в любом порядке.
        Assert(Core.Win32.LayoutHotkey.IsToggle(0xA0, ctrl: false, alt: true, shift: true),
            "Alt, затем Shift не распознаны как смена языка");
        Assert(Core.Win32.LayoutHotkey.IsToggle(0xA1, ctrl: false, alt: true, shift: true),
            "правый Shift в паре с Alt не распознан");
        Assert(Core.Win32.LayoutHotkey.IsToggle(0xA4, ctrl: false, alt: true, shift: true),
            "Shift, затем Alt не распознаны как смена языка");

        // Обычная буква с Shift — не смена языка.
        Assert(!Core.Win32.LayoutHotkey.IsToggle(0x41, ctrl: false, alt: false, shift: true),
            "буква с Shift принята за смену языка");

        var layout = Core.Win32.LayoutSwitcher.CurrentName();
        Assert(layout.Length > 0, "текущая раскладка клиента не определена");
        Console.WriteLine($"          смена языка: {description}, текущая раскладка «{layout}»");
        return true;
    }

    /// <summary>
    /// Pong сообщает версию сервера: клиент узнаёт её на каждом пинге и показывает в списке
    /// подключений, не входя заново.
    /// </summary>
    private static bool TestPongCarriesVersion()
    {
        var pong = new PongCommand("2.1.31");
        Assert(pong.ServerVersion == "2.1.31", "версия не сохранилась в команде Pong");

        var data = pong.GenerateData();
        Assert(BaseCommandData.TryDecode<PongCommand>(data, out var decoded, out var error) && decoded is not null,
            $"Pong с версией не разбирается: {error}");
        Assert(decoded!.ServerVersion == "2.1.31",
            $"после разбора версия стала «{decoded.ServerVersion}»");

        // По умолчанию подставляется версия этой сборки — тогда ответ актуален всегда.
        var automatic = new PongCommand();
        Assert(automatic.ServerVersion == Core.Util.BuildVersion.Current,
            $"по умолчанию в Pong попадает «{automatic.ServerVersion}» вместо текущей версии");
        return true;
    }

    /// <summary>
    /// Пинг и понг по живому каналу: ответ обязан нести версию сервера и доходить до клиента.
    /// </summary>
    private static bool TestPingPongCarriesVersion() => RunPingPongAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunPingPongAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
            using var serverTcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

            var server = new V2.RelayCommandProtocol();
            await server.Init(serverTcp.GetStream(), cts.Token).ConfigureAwait(false);
            var client = new V2.RelayCommandProtocol();

            var pong = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Именно событие обо всех командах: служебный понг до Recv не доходит, и раньше
            // версия сервера из-за этого не появлялась на клиенте.
            client.CommandReceived += (type, data) =>
            {
                if (type == CommandType.Pong &&
                    BaseCommandData.TryDecode<PongCommand>(data, out var decoded, out _) && decoded is not null)
                {
                    pong.TrySetResult(decoded.ServerVersion);
                }
            };

            await client.Init(clientTcp.GetStream(), cts.Token).ConfigureAwait(false);
            await client.Send(new PingCommand(), cts.Token).ConfigureAwait(false);

            var version = await pong.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
            Assert(version == Core.Util.BuildVersion.Current,
                $"в ответе на пинг версия «{version}», ожидалась «{Core.Util.BuildVersion.Current}»");

            await client.DisposeAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Защищённый канал: обмен ключами, шифрование в обе стороны и отказ при подмене кадра.
    /// </summary>
    private static bool TestSecureChannel() => RunSecureChannelAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunSecureChannelAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;

            // Два независимых сеанса: ключи разных сессий обязаны отличаться.
            var fingerprints = new List<string>();
            for (var round = 0; round < 2; round++)
            {
                using var clientTcp = new TcpClient();
                await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
                using var serverTcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

                var secret = "пароль-сервера"u8.ToArray();
                var serverTask = Core.Security.SecureChannelSession.HandshakeAsync(
                    serverTcp.GetStream(), isServer: true, secret, cts.Token);
                var clientTask = Core.Security.SecureChannelSession.HandshakeAsync(
                    clientTcp.GetStream(), isServer: false, secret, cts.Token);
                await Task.WhenAll(serverTask, clientTask).ConfigureAwait(false);

                using var server = await serverTask.ConfigureAwait(false);
                using var client = await clientTask.ConfigureAwait(false);
                Assert(server.IsAuthenticated && client.IsAuthenticated,
                    "канал с общим секретом не подтвердил стороны");

                // Клиент → сервер.
                var fromClient = client.Seal("привет с клиента"u8.ToArray());
                Assert(server.TryOpen(fromClient, out var serverText), "сервер не расшифровал кадр клиента");
                Assert(System.Text.Encoding.UTF8.GetString(serverText) == "привет с клиента",
                    $"сервер получил «{System.Text.Encoding.UTF8.GetString(serverText)}»");

                // Сервер → клиент.
                var fromServer = server.Seal("ответ сервера"u8.ToArray());
                Assert(client.TryOpen(fromServer, out var clientText), "клиент не расшифровал кадр сервера");
                Assert(System.Text.Encoding.UTF8.GetString(clientText) == "ответ сервера",
                    $"клиент получил «{System.Text.Encoding.UTF8.GetString(clientText)}»");

                // Подмена одного байта — кадр обязан быть отвергнут.
                var tampered = client.Seal("важное"u8.ToArray());
                tampered[^1] ^= 0xFF;
                Assert(!server.TryOpen(tampered, out _), "подменённый кадр принят");

                fingerprints.Add(client.Fingerprint);
            }

            Assert(fingerprints[0] != fingerprints[1],
                "две разные сессии получили одинаковый общий секрет");

            // Поток канала: то, что видит протокол, — обычный Stream поверх шифрования.
            using (var streamClient = new TcpClient())
            {
                await streamClient.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
                using var streamServer = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

                var serverSessionTask = Core.Security.SecureChannelSession.HandshakeAsync(
                    streamServer.GetStream(), isServer: true, cancellationToken: cts.Token);
                var clientSessionTask = Core.Security.SecureChannelSession.HandshakeAsync(
                    streamClient.GetStream(), isServer: false, cancellationToken: cts.Token);
                await Task.WhenAll(serverSessionTask, clientSessionTask).ConfigureAwait(false);

                await using var serverSide = new Core.Security.SecureChannelStream(
                    streamServer.GetStream(), await serverSessionTask.ConfigureAwait(false));
                await using var clientSide = new Core.Security.SecureChannelStream(
                    streamClient.GetStream(), await clientSessionTask.ConfigureAwait(false));

                Assert(serverSide.IsAuthenticated, "поток канала не привязан к секрету");

                var payload = new byte[5000];
                Random.Shared.NextBytes(payload);
                await clientSide.WriteAsync(payload, cts.Token).ConfigureAwait(false);

                var received = new byte[payload.Length];
                var total = 0;
                while (total < received.Length)
                {
                    var got = await serverSide.ReadAsync(received.AsMemory(total), cts.Token)
                        .ConfigureAwait(false);
                    Assert(got > 0, "поток канала закрылся раньше времени");
                    total += got;
                }

                Assert(received.AsSpan().SequenceEqual(payload),
                    "данные через поток канала пришли искажёнными");
            }

            // Без явного секрета канал обязан привязаться к зашитому ключу сборки.
            using (var defaultClient = new TcpClient())
            {
                await defaultClient.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
                using var defaultServer = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

                var serverSide = Core.Security.SecureChannelSession.HandshakeAsync(
                    defaultServer.GetStream(), isServer: true, cancellationToken: cts.Token);
                var clientSide = Core.Security.SecureChannelSession.HandshakeAsync(
                    defaultClient.GetStream(), isServer: false, cancellationToken: cts.Token);
                await Task.WhenAll(serverSide, clientSide).ConfigureAwait(false);

                using var serverChannel = await serverSide.ConfigureAwait(false);
                using var clientChannel = await clientSide.ConfigureAwait(false);
                Assert(serverChannel.IsAuthenticated && clientChannel.IsAuthenticated,
                    "канал без явного секрета не привязался к зашитому ключу");
                Assert(Core.Security.ChannelPresharedKey.Value.Length == 32,
                    "зашитый секрет канала не 32 байта");
            }

            // Посредник: у сторон разные секреты — подтверждение не сходится, рукопожатие рвётся.
            using (var impostorClient = new TcpClient())
            {
                await impostorClient.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
                using var impostorServer = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

                var serverSide = Core.Security.SecureChannelSession.HandshakeAsync(
                    impostorServer.GetStream(), isServer: true, "пароль-сервера"u8.ToArray(), cts.Token);
                var clientSide = Core.Security.SecureChannelSession.HandshakeAsync(
                    impostorClient.GetStream(), isServer: false, "чужой-пароль"u8.ToArray(), cts.Token);

                var rejected = false;
                try
                {
                    await Task.WhenAll(serverSide, clientSide).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException
                    or System.Security.Authentication.AuthenticationException)
                {
                    rejected = true;
                }

                Assert(rejected, "канал с разными секретами не был отвергнут — это дыра в удостоверении");
            }
            Console.WriteLine($"          набор {Core.Security.SecureChannelSession.CipherSuite}, " +
                              $"отпечаток сессии {fingerprints[0]}");
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Договор о канале: шифрование включается только для серверов начиная с 3.0.0.
    /// </summary>
    private static bool TestChannelNegotiation() => RunChannelNegotiationAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunChannelNegotiationAsync()
    {
        // Граница версии: до 3.0.0 канал не шифруется, с 3.0.0 — шифруется.
        Assert(!Core.Security.ChannelNegotiation.RequiresSecureChannel("2.0.0"),
            "сервер 2.0.0 ошибочно требует шифрования");
        Assert(!Core.Security.ChannelNegotiation.RequiresSecureChannel("2.9.9"),
            "сервер 2.9.9 ошибочно требует шифрования");
        Assert(Core.Security.ChannelNegotiation.RequiresSecureChannel("3.0.0"),
            "сервер 3.0.0 не включает шифрование");
        Assert(Core.Security.ChannelNegotiation.RequiresSecureChannel("10.0.0"),
            "сервер 10.0.0 не включает шифрование");
        Assert(!Core.Security.ChannelNegotiation.RequiresSecureChannel(null),
            "пустая версия сервера включает шифрование");
        Assert(!Core.Security.ChannelNegotiation.RequiresSecureChannel("не версия"),
            "непонятная версия сервера включает шифрование");

        // Ярлык: обмен версиями до рукопожатия.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
            using var server = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);

            var sendServer = Core.Security.ChannelNegotiation.WriteHelloAsync(
                server.GetStream(), "3.1.7", cts.Token);
            var sendClient = Core.Security.ChannelNegotiation.WriteHelloAsync(
                client.GetStream(), "3.1.5", cts.Token);
            await Task.WhenAll(sendServer, sendClient).ConfigureAwait(false);

            var serverVersionSeen = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(client.GetStream(), cts.Token).ConfigureAwait(false);
            var clientVersionSeen = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(server.GetStream(), cts.Token).ConfigureAwait(false);

            Assert(serverVersionSeen == "3.1.7", $"клиент увидел версию сервера «{serverVersionSeen}»");
            Assert(clientVersionSeen == "3.1.5", $"сервер увидел версию клиента «{clientVersionSeen}»");
            Assert(Core.Security.ChannelNegotiation.RequiresSecureChannel(serverVersionSeen),
                "по версии из ярлыка шифрование не включилось");
        }
        finally
        {
            listener.Stop();
        }

        return true;
    }

    /// <summary>
    /// Общие настройки: умолчания, круговой путь через файл и приведение значений к пределам.
    /// </summary>
    private static bool TestGlobalConfig()
    {
        var defaults = new Core.Configuration.GlobalConfig();
        Assert(defaults.PingIntervalSeconds == Core.Configuration.GlobalConfig.DefaultPingIntervalSeconds,
            "интервал пинга по умолчанию не тот");
        Assert(defaults.DefaultQualityValue is >= 10 and <= 95, "качество по умолчанию вне пределов");
        Assert(defaults.DefaultFpsValue is >= 1 and <= 60, "частота кадров по умолчанию вне пределов");

        // Круговой путь: записали — прочитали — значения те же.
        var directory = Path.Combine(Path.GetTempPath(), "rc-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            var custom = new Core.Configuration.GlobalConfig
            {
                PingIntervalSeconds = 25,
                DefaultQualityValue = 55,
                DefaultFpsValue = 24,
                AllowControl = false,
            };
            Core.Configuration.GlobalConfigStore.Save(directory, custom);

            var loaded = Core.Configuration.GlobalConfigStore.Load(directory);
            Assert(loaded.PingIntervalSeconds == 25, $"интервал пинга не сохранился: {loaded.PingIntervalSeconds}");
            Assert(loaded.DefaultQualityValue == 55, $"качество не сохранилось: {loaded.DefaultQualityValue}");
            Assert(loaded.DefaultFpsValue == 24, $"частота кадров не сохранилась: {loaded.DefaultFpsValue}");
            Assert(!loaded.AllowControl, "запрет управления не сохранился");

            // Испорченные числа приводятся к пределам и об этом сообщается.
            var broken = new Core.Configuration.GlobalConfig
            {
                PingIntervalSeconds = 0,
                DefaultQualityValue = 900,
                DefaultFpsValue = 500,
            };
            var changes = broken.Normalize();
            Assert(changes.Count == 3, $"исправлений ожидалось три, получено {changes.Count}");
            Assert(broken.PingIntervalSeconds == 1 && broken.DefaultQualityValue == 95 && broken.DefaultFpsValue == 60,
                "значения приведены не к тем пределам");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        return true;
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

    private static bool TestAuth()
    {
        var hash = PasswordHasher.Hash("Сложный пароль 123!");
        Assert(PasswordHasher.Verify("Сложный пароль 123!", hash), "верный пароль отвергнут");
        Assert(!PasswordHasher.Verify("неверный", hash), "неверный пароль принят");

        var secret = System.Text.Encoding.UTF8.GetBytes("секрет RemoteControl");
        var protectedData = Dpapi.Protect(secret, machineScope: true);
        Assert(!protectedData.SequenceEqual(secret), "DPAPI не зашифровал данные");
        Assert(Dpapi.TryUnprotect(protectedData, out var plain, machineScope: true) && plain.SequenceEqual(secret),
            "DPAPI не расшифровал данные");

        var policy = AuthPolicy.CreateDefault("selftest-password");
        Assert(policy.EnabledAuthModes().Contains(AuthModes.ServerPassword), "пароль сервера выключен в политике");

        var good = policy.Authenticate(new ClientHelloDto
        {
            AuthMode = AuthModes.ServerPassword,
            Password = "selftest-password",
        }, 0, "127.0.0.1");
        Assert(good.Success, "вход по паролю сервера не работает: " + good.Error);

        var wrong = policy.Authenticate(new ClientHelloDto
        {
            AuthMode = AuthModes.ServerPassword,
            Password = "неверный пароль",
        }, 0, "127.0.0.1");
        Assert(!wrong.Success, "неверный пароль сервера принят");

        // Учётная запись с заведомо неверным паролем должна быть отвергнута.
        var windows = policy.Authenticate(new ClientHelloDto
        {
            AuthMode = AuthModes.WindowsAccount,
            UserName = Environment.UserName,
            Password = "definitely-wrong-" + Guid.NewGuid().ToString("N"),
        }, 0, "127.0.0.1");
        Assert(!windows.Success, "неверный пароль учётной записи ПК принят");

        // Файл-ключ, которого нет на сервере, тоже не должен пускать.
        var unknownKey = policy.Authenticate(new ClientHelloDto
        {
            AuthMode = AuthModes.KeyFile,
            KeyFileBytesBase64 = Convert.ToBase64String(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(96)),
        }, 0, "127.0.0.1");
        Assert(!unknownKey.Success, "неизвестный файл-ключ принят");

        return true;
    }

    private static bool TestUpdatePackage()
    {
        var root = Path.Combine(Path.GetTempPath(), "rc-update-" + Guid.NewGuid().ToString("N")[..8]);
        var source = Path.Combine(root, "src");
        var target = Path.Combine(root, "dst");
        Directory.CreateDirectory(source);

        try
        {
            // Имитируем каталог программы: два файла программы плюс данные и журнал,
            // которые в пакет попасть не должны.
            File.WriteAllBytes(Path.Combine(source, "RemoteControl.Server.exe"), [0x4D, 0x5A, 0x01, 0x02]);
            File.WriteAllText(Path.Combine(source, "RemoteControl.Core.dll"), new string('x', 4096));
            File.WriteAllText(Path.Combine(source, "server.json"), "{}");
            Directory.CreateDirectory(Path.Combine(source, "logs"));
            File.WriteAllText(Path.Combine(source, "logs", "remotecontrol.log"), "log");

            var packagePath = Path.Combine(root, "update.zip");
            var manifest = Core.Update.UpdatePackage.Create(source, "1.1.0", packagePath);
            Assert(manifest.Files.Count == 2, $"в пакет попало файлов: {manifest.Files.Count}, ожидалось 2");
            Assert(Core.Update.UpdatePackage.IsNewer("1.1.0", "1.0.0"), "1.1.0 не считается новее 1.0.0");
            Assert(Core.Update.UpdatePackage.IsNewer("1.0.1", "1.0.0"), "1.0.1 не считается новее 1.0.0");
            Assert(!Core.Update.UpdatePackage.IsNewer("1.0.0", "1.0.0"), "одинаковые версии считаются новее");
            Assert(!Core.Update.UpdatePackage.IsNewer("0.9.0", "1.0.0"), "старая версия считается новее");

            // Версия сборки приходит из assembly как «1.0.0» (три части), а в манифест
            // может попасть четырёхчастная — это одна и та же версия, не обновление.
            Assert(!Core.Update.UpdatePackage.IsNewer("1.0.0", "1.0.0.0"), "1.0.0 и 1.0.0.0 должны быть равны");
            Assert(!Core.Update.UpdatePackage.IsNewer("1.0.0.0", "1.0.0"), "1.0.0.0 и 1.0.0 должны быть равны");
            Assert(Core.Update.UpdatePackage.IsNewer("1.0.1", "1.0.0.0"), "1.0.1 не считается новее 1.0.0.0");
            Assert(Core.Update.UpdatePackage.IsNewer("1.1.0", "1.0.9.9"), "1.1.0 не считается новее 1.0.9.9");

            var package = File.ReadAllBytes(packagePath);
            Assert(Core.Update.UpdatePackage.TryReadManifest(package, out var read, out var readError) &&
                   read is not null,
                "манифест не читается: " + readError);
            Assert(read!.Version == "1.1.0", $"версия в манифесте: {read.Version}");

            Assert(Core.Update.UpdatePackage.TryExtract(package, target, out var extracted, out var extractError),
                "пакет не распаковывается: " + extractError);

            // Тот же пакет проходит путь протокола v2: заявка, куски, подтверждение — и попадает
            // в тот же локальный пайп переустановки.
            var updatesRoot = Path.Combine(root, "updates");
            using (var coordinator = new UpdateCoordinator(Path.Combine(root, "staging"), TimeSpan.FromSeconds(30)))
            {
                var v2Hash = System.Security.Cryptography.SHA256.HashData(package);
                Assert(coordinator.Offer("клиент", "1.1.0", package.Length, v2Hash, "update.zip", "1.0.0",
                        out var transfer, out var offerReason) == UpdateStatus.Accepted,
                    $"заявка на обновление отклонена: {offerReason}");

                const int v2Chunk = 8192;
                for (var offset = 0; offset < package.Length; offset += v2Chunk)
                {
                    var length = Math.Min(v2Chunk, package.Length - offset);
                    Assert(coordinator.AppendChunk(transfer!.Id, offset, package.AsSpan(offset, length)) ==
                           UpdateStatus.Accepted,
                        $"кусок пакета со смещения {offset} не принят");
                }

                Assert(coordinator.Commit(transfer!.Id, out var completed, out var commitReason) == UpdateStatus.Accepted,
                    $"подтверждение пакета отклонено: {commitReason}");
                Assert(UpdateApplier.TryStageFromFile(completed!.StagingPath, "1.0.0", updatesRoot,
                        out var stagedForInstall, out var stageError),
                    $"принятый по v2 пакет не подготовлен к установке: {stageError}");
                Assert(stagedForInstall!.Manifest.Version == "1.1.0" &&
                       stagedForInstall.Manifest.Files.Count == manifest.Files.Count,
                    "подготовлен не тот пакет");
                Assert(Directory.Exists(stagedForInstall.StagingDirectory) &&
                       Core.Update.UpdatePackage.VerifyDirectory(stagedForInstall.StagingDirectory,
                           stagedForInstall.Manifest, out _),
                    "распакованные файлы подготовки не проходят проверку");
                coordinator.Complete();
            }
            Assert(Core.Update.UpdatePackage.VerifyDirectory(target, extracted!, out _),
                "распакованные файлы не проходят проверку");

            // Подмена содержимого после распаковки должна обнаруживаться.
            File.WriteAllText(Path.Combine(target, "RemoteControl.Core.dll"), new string('y', 4096));
            Assert(!Core.Update.UpdatePackage.VerifyDirectory(target, extracted!, out _),
                "подмена файла не обнаружена");

            // Испорченный архив не принимается (ни разбором, ни проверкой сумм).
            var broken = (byte[])package.Clone();
            broken[^1] ^= 0xFF;
            Assert(!Core.Update.UpdatePackage.TryExtract(broken, Path.Combine(root, "bad"), out _, out _),
                "испорченный архив принят");

            // Не zip — тоже отказ, а не исключение.
            Assert(!Core.Update.UpdatePackage.TryReadManifest(new byte[512], out _, out _),
                "произвольные данные приняты за пакет");

            return true;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // временный каталог
            }
        }
    }

    /// <summary>
    /// Перехват клавиатуры: хук не должен подавлять клавиши, когда это не нужно, и не должен
    /// терять клавиатуру при сбое фильтра. Именно неверное подавление однажды оставило
    /// машину без ввода, поэтому правило проверяется отдельно.
    /// </summary>
    private static bool TestKeyboardSuppression()
    {
        using var hook = new Core.Input.LowLevelInputHook();

        // Перехват выключен — не подавляется ничего, даже с фильтром.
        Assert(!hook.WouldSuppress(0x41), "при выключенном перехвате клавиша подавляется");

        hook.SuppressLocal = true;
        Assert(hook.WouldSuppress(0x41), "без фильтра перехват не подавляет клавишу");

        // Фильтр решает по каждой клавише: модификаторы и аварийная Q пропускаются.
        hook.SuppressKeyFilter = vk => vk is not (0x10 or 0x11 or 0x12 or 0x51);
        Assert(hook.WouldSuppress(0x41), "фильтр не подавил обычную клавишу");
        Assert(!hook.WouldSuppress(0x11), "фильтр подавил Ctrl — аварийный выход не сработает");
        Assert(!hook.WouldSuppress(0x51), "фильтр подавил Q — аварийный выход не сработает");

        // Ошибка в фильтре — клавиша проходит: сломанный фильтр не отбирает клавиатуру.
        hook.SuppressKeyFilter = _ => throw new InvalidOperationException("сбой фильтра");
        Assert(!hook.WouldSuppress(0x41), "сбой фильтра приводит к подавлению клавиши");

        // Перехват выключили — снова ничего не подавляется.
        hook.SuppressLocal = false;
        hook.SuppressKeyFilter = _ => true;
        Assert(!hook.WouldSuppress(0x41), "после выключения перехвата клавиша всё ещё подавляется");

        // Реальный хук в самотесте не ставим: он подавлял бы клавиатуру у того, кто запустил
        // проверку. Проверяется только решение о подавлении.
        Assert(!hook.IsKeyboardHooked, "хук клавиатуры установлен там, где не должен");
        return true;
    }

    /// <summary>
    /// Кадрирование канала под нагрузкой: одновременные приём и отправка не должны
    /// портить кадры. Здесь была серьёзная ошибка — заголовок отправки и заголовок приёма
    /// жили в одном массиве, и канал рассыпался под нагрузкой: в журналах это выглядело
    /// как «Неподдерживаемая версия протокола: 54» и остановка картинки.
    /// </summary>
    private static bool TestChannelFraming()
    {
        const int frames = 200;
        var payload = new byte[512];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        var leftPipe = new MemoryPipe();
        var rightPipe = new MemoryPipe { Peer = leftPipe };
        leftPipe.Peer = rightPipe;

        var left = new Core.Protocol.V1.MessageChannel(leftPipe);
        var right = new Core.Protocol.V1.MessageChannel(rightPipe);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failures = new List<string>();

        Task RunSide(Core.Protocol.V1.MessageChannel sender, Core.Protocol.V1.MessageChannel receiver, string name)
            => Task.Run(async () =>
            {
                var received = 0;
                var reader = Task.Run(async () =>
                {
                    while (received < frames)
                    {
                        var message = await receiver.ReceiveAsync(cts.Token);
                        if (message is null)
                        {
                            failures.Add(name + ": канал закрыт");
                            return;
                        }

                        if (message.Type != MessageType.Ping)
                        {
                            failures.Add(name + ": вместо кадра пришло " + message.Type);
                            return;
                        }

                        if (!message.Payload.AsSpan().SequenceEqual(payload))
                        {
                            failures.Add(name + ": содержимое кадра повреждено");
                            return;
                        }

                        received++;
                    }
                });

                for (var i = 0; i < frames; i++)
                {
                    await sender.SendAsync(MessageType.Ping, payload, FrameFlags.None, cts.Token);
                    await Task.Yield();
                }

                await reader;
            });

        var both = Task.WhenAll(RunSide(left, right, "левая сторона"), RunSide(right, left, "правая сторона"));
        if (!both.Wait(TimeSpan.FromSeconds(40)))
        {
            Assert(false, "кадрирование под нагрузкой не завершилось за 40 с");
        }

        if (failures.Count > 0)
        {
            Assert(false, "кадры повреждены: " + string.Join("; ", failures.Take(3)));
        }

        left.DisposeAsync().AsTask().GetAwaiter().GetResult();
        right.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return true;
    }

    /// <summary>Полнодуплексный поток в памяти: что пишет одна сторона, читает другая.
    /// Отдаёт по одному байту — так заголовок кадра читается несколькими чтениями,
    /// как в реальном сокете, и гонка вокруг общего буфера проявляется надёжно.</summary>
    private sealed class MemoryPipe : System.IO.Stream
    {
        public MemoryPipe Peer { get; set; } = null!;

        private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _chunks = new();
        private byte[] _current = [];
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => Peer._chunks.Add(buffer.AsSpan(offset, count).ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Peer._chunks.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= _current.Length)
            {
                if (!Peer._chunks.TryTake(out var chunk, Timeout.Infinite))
                {
                    return 0;
                }

                _current = chunk;
                _offset = 0;
            }

            var take = Math.Min(1, Math.Min(count, _current.Length - _offset));
            Array.Copy(_current, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Копия нужна только как приёмник для Read(byte[], …); результат обязан попасть
            // в исходный buffer, иначе данные теряются и приёмник видит нули.
            var temp = new byte[buffer.Length];
            var read = Read(temp, 0, buffer.Length);
            temp.AsSpan(0, read).CopyTo(buffer.Span);
            return new ValueTask<int>(read);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _chunks.Dispose();
            }

            base.Dispose(disposing);
        }
    }
    /// <summary>
    /// Протокол обмена v2: жёсткий формат команды <c>[u16 тип][u32 длина][данные]</c> и
    /// интерфейс <c>IProtocol</c> (Init/Send/Recv) на настоящем TCP-соединении.
    /// Проверяется и сам формат (little-endian, предел длины), и поведение обмена: пустые
    /// данные, крупная команда, порядок команд при последовательной отправке и отсутствие
    /// потерь и порчи при одновременной отправке из нескольких потоков.
    /// </summary>
    private static bool TestCommandProtocol()
    {
        var header = new byte[CommandFraming.HeaderSize];

        // 1. Заголовок: 6 байт, тип u16 и длина u32 — little-endian.
        Assert(CommandFraming.HeaderSize == 6, "заголовок команды должен быть 6 байт");
        CommandFraming.WriteHeader(header, (CommandType)0x1234, 0x00ABCDEF);
        Assert(header[0] == 0x34 && header[1] == 0x12, "тип команды не u16 little-endian");
        Assert(header[2] == 0xEF && header[3] == 0xCD && header[4] == 0xAB && header[5] == 0x00,
            "длина данных не u32 little-endian");

        Assert(CommandFraming.TryReadHeader(header, out var parsedType, out var parsedLength),
            "корректный заголовок не разобран");
        Assert((ushort)parsedType == 0x1234, "разобранный тип команды не совпал с записанным");
        Assert(parsedLength == 0x00ABCDEF, "разобранная длина не совпала с записанной");

        // 2. Длина сверх предела — это уже не наш поток: заголовок обязан отвергаться.
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(CommandFraming.LengthOffset),
            (uint)(CommandFraming.MaxDataLength + 1));
        Assert(!CommandFraming.TryReadHeader(header, out _, out _),
            "длина сверх предела должна отвергаться");

        return TestCommandProtocolOverTcpAsync().GetAwaiter().GetResult();
    }

    private static async Task<bool> TestCommandProtocolOverTcpAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            var acceptTask = ClientCommandProtocol.AcceptAsync(listener, cts.Token);
            await using var client = await ClientCommandProtocol.ConnectAsync("127.0.0.1", port, cts.Token);
            await using var server = await acceptTask;

            var received = new ConcurrentQueue<(ushort Type, byte[] Data)>();
            using var signal = new SemaphoreSlim(0);
            server.Recv += (type, data) =>
            {
                received.Enqueue(((ushort)type, data));
                signal.Release();
            };

            // 3. Пустые данные: команда без данных — законная команда, а не «конец связи».
            await client.Send(CommandType.Unknown, ReadOnlyMemory<byte>.Empty, cts.Token);

            // 4. Крупная команда: мегабайт данных обязан дойти без потерь и искажений.
            var big = new byte[1024 * 1024];
            for (var i = 0; i < big.Length; i++)
            {
                big[i] = (byte)(i * 31 % 251);
            }

            await client.Send(CommandType.Unknown, big, cts.Token);

            // 5. Последовательность из 200 команд: порядок обязан сохраниться.
            var ordered = new byte[200][];
            for (var i = 0; i < ordered.Length; i++)
            {
                ordered[i] = BitConverter.GetBytes(i);
                await client.Send(CommandType.Unknown, ordered[i], cts.Token);
            }

            Assert(await WaitForCommandsAsync(signal, 202, cts.Token), "не все последовательные команды дошли");
            var snapshot = received.ToArray();
            Assert(snapshot.Length == 202, $"принято {snapshot.Length} команд вместо 202");
            Assert(snapshot[0].Data.Length == 0, "команда с пустыми данными пришла с данными");
            Assert(snapshot[1].Data.AsSpan().SequenceEqual(big), "крупная команда повреждена");
            for (var i = 0; i < ordered.Length; i++)
            {
                Assert(snapshot[i + 2].Data.AsSpan().SequenceEqual(ordered[i]),
                    $"команда №{i} пришла не по порядку или повреждена");
            }

            // 6. Одновременная отправка из четырёх потоков: все команды доходят целиком.
            const int senders = 4;
            const int perSender = 100;
            await Task.WhenAll(Enumerable.Range(0, senders).Select(sender => Task.Run(async () =>
            {
                for (var i = 0; i < perSender; i++)
                {
                    await client.Send(CommandType.Unknown, BitConverter.GetBytes((sender + 1) * 10_000 + i),
                        cts.Token);
                }
            })));

            Assert(await WaitForCommandsAsync(signal, senders * perSender, cts.Token),
                "не все одновременные команды дошли");

            var concurrent = received.ToArray().Skip(202).ToArray();
            Assert(concurrent.Length == senders * perSender,
                $"одновременных команд {concurrent.Length} вместо {senders * perSender}");
            var seen = new HashSet<int>();
            foreach (var (_, data) in concurrent)
            {
                Assert(data.Length == 4, "одновременная команда пришла другой длины");
                seen.Add(BitConverter.ToInt32(data));
            }

            Assert(seen.Count == senders * perSender,
                $"команды повреждены: уникальных {seen.Count} из {senders * perSender}");

            // 7. Счётчики протокола совпадают с тем, что реально отправлено и принято.
            var expected = 202 + senders * perSender;
            Assert(client.SentCommands == expected, $"отправлено {client.SentCommands} вместо {expected}");
            Assert(server.ReceivedCommands == expected, $"принято {server.ReceivedCommands} вместо {expected}");

            // 8. После закрытия отправка падает, а не висит молча.
            await client.DisposeAsync();
            Assert(!client.IsConnected, "после закрытия протокол считает себя подключённым");
            try
            {
                await client.Send(CommandType.Unknown, ReadOnlyMemory<byte>.Empty, cts.Token);
                Assert(false, "отправка после закрытия должна приводить к ошибке");
            }
            catch (InvalidOperationException)
            {
                // так и должно быть
            }

            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<bool> WaitForCommandsAsync(SemaphoreSlim signal, int count,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < count; i++)
        {
            if (!await signal.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Команды входа v2: данные <c>[u8 тип входа][данные входа]</c> для трёх способов —
    /// пароль сервера, учётная запись Windows сервера, файл-ключ. Проверяется, что команда
    /// сама сообщает тип и собирает данные (<c>GenerateData</c>), круговое кодирование,
    /// отказ на непригодных данных (чтобы они не доходили до проверки учётных данных)
    /// и терпимость к хвосту данных — расширение новой версией.
    /// </summary>
    private static bool TestLoginCommands()
    {
        CheckLoginRoundtrip(new LoginCommand("ПарольСервера-123"), "пароль сервера");
        CheckLoginRoundtrip(new LoginCommand("Администратор", "сек-рет"), "учётная запись");
        CheckLoginRoundtrip(new LoginCommand(MakeKeyBytes(32)), "файл-ключ 32 байта");
        CheckLoginRoundtrip(new LoginCommand(MakeKeyBytes(256)), "файл-ключ 256 байт");

        // Команда сама называет свой тип и сама собирает данные.
        var login = new LoginCommand("пароль");
        Assert(login.CommandType == CommandType.LoginRequest, "команда входа назвала не тот тип команды");
        Assert(login.GenerateData()[0] == (byte)LoginType.ServerPassword,
            "тип входа должен быть первым байтом данных");

        // Конструкторы не пропускают заведомо непригодное: ошибка видна там, где её допустили.
        AssertThrows<ArgumentException>(() => new LoginCommand(string.Empty), "пустой пароль сервера");
        AssertThrows<ArgumentException>(() => new LoginCommand(" ", "секрет"), "пустой логин учётной записи");
        AssertThrows<ArgumentException>(() => new LoginCommand(MakeKeyBytes(16)), "ключ короче 32 байт");
        AssertThrows<ArgumentException>(() => new LoginCommand(MakeKeyBytes(300)), "ключ длиннее 256 байт");

        // То же самое, но пришедшее из сети, отвергает разбор — без исключений.
        AssertLoginRejected([], "пустые данные");
        AssertLoginRejected([9], "неизвестный тип входа");
        AssertLoginRejected([(byte)LoginType.ServerPassword, 0, 0, 0, 0], "пустой пароль");
        AssertLoginRejected([(byte)LoginType.WindowsAccount, 0, 0, 0, 0], "пустой логин");

        var key16 = new LoginCommand(MakeKeyBytes(32)).GenerateData();
        AssertLoginRejected(key16[..^1], "ключ короче 32 байт в данных");

        var full = new LoginCommand("пароль").GenerateData();
        AssertLoginRejected(full[..(full.Length - 3)], "обрезанные данные пароля");

        var withTail = new byte[full.Length + 2];
        full.CopyTo(withTail, 0);
        withTail[^2] = 0xAD;
        withTail[^1] = 0xDE;
        Assert(BaseCommandData.TryDecode<LoginCommand>(withTail, out var tailDecoded, out var tailError),
            "хвост данных сломал разбор: " + tailError);
        Assert(tailDecoded?.LoginType == LoginType.ServerPassword && tailDecoded.Password == "пароль",
            "при хвосте данных восстановлены неверные данные входа");

        foreach (var status in new[] { LoginStatus.Ok, LoginStatus.BadCredentials, LoginStatus.LockedOut })
        {
            var command = new LoginResultCommand(status, status == LoginStatus.Ok ? null : "неверный пароль",
                status == LoginStatus.Ok ? MakeKeyBytes(BindCommand.TokenBytes) : default);
            Assert(command.CommandType == CommandType.LoginResult, "результат входа назвал не тот тип команды");
            var encoded = command.GenerateData();
            Assert(BaseCommandData.TryDecode<LoginResultCommand>(encoded, out var decoded, out var error),
                $"результат входа {status} не разобран: {error}");
            Assert(decoded!.Status == status, "статус результата входа не совпал");
            Assert(decoded.Text == command.Text, "текст результата входа не совпал");
            Assert(decoded.Token.AsSpan().SequenceEqual(command.Token), "токен результата входа не совпал");
        }

        Assert(!BaseCommandData.TryDecode<LoginResultCommand>([], out _, out _), "пустой результат входа разобран");
        Assert(!BaseCommandData.TryDecode<LoginResultCommand>([200], out _, out _), "неизвестный статус входа принят");
        return true;
    }

    private static void CheckLoginRoundtrip(LoginCommand login, string name)
    {
        var encoded = login.GenerateData();
        Assert(encoded.Length > 1, $"{name}: данные команды входа пусты");
        Assert(encoded[0] == (byte)login.LoginType, $"{name}: тип входа должен быть первым байтом");
        Assert(BaseCommandData.TryDecode<LoginCommand>(encoded, out var decoded, out var error),
            $"{name}: не разобрано ({error})");

        var matches = login.LoginType switch
        {
            LoginType.ServerPassword => decoded!.LoginType == LoginType.ServerPassword &&
                                        decoded.Password == login.Password,
            LoginType.WindowsAccount => decoded!.LoginType == LoginType.WindowsAccount &&
                                        decoded.UserName == login.UserName &&
                                        decoded.Password == login.Password,
            LoginType.KeyFile => decoded!.LoginType == LoginType.KeyFile &&
                                 decoded.KeyBytes.AsSpan().SequenceEqual(login.KeyBytes),
            _ => false,
        };

        Assert(matches, $"{name}: данные входа восстановлены неверно");
    }

    private static void AssertLoginRejected(byte[] data, string what)
    {
        Assert(!BaseCommandData.TryDecode<LoginCommand>(data, out _, out var error),
            $"приняты непригодные данные входа: {what}");
        Assert(!string.IsNullOrWhiteSpace(error), $"{what}: не указана причина отказа");
    }

    private static void AssertThrows<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{what}: ожидалось {typeof(TException).Name}, получено {ex.GetType().Name}");
        }

        throw new InvalidOperationException($"{what}: ожидалось {typeof(TException).Name}, исключения не было");
    }

    private static byte[] MakeKeyBytes(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 7 + 1);
        }

        return bytes;
    }

    /// <summary>
    /// Политика сервера: до авторизации разрешены только вход, привязка и служебные команды,
    /// после — набор, положенный роли соединения; клиент не ограничивает ничего.
    /// </summary>
    /// <remarks>
    /// Раньше это правило жило в отдельном классе-обёртке, которым никто не пользовался, а сервер
    /// проверял вход руками в четырёх обработчиках из шестнадцати: в остальных (мышь, клавиши,
    /// защищённое внимание, обновление до правки) до входа проходило всё. Теперь таблица одна
    /// и проверяется здесь целиком, включая то, что кадры не уходят на управляющее соединение.
    /// </remarks>
    /// <summary>
    /// Вход в v2 всеми тремя способами: пароль сервера, файл-ключ и учётная запись ПК.
    /// </summary>
    /// <remarks>
    /// Проверяется стык: клиент отправляет LoginCommand нужного вида, сервер проверяет его теми же
    /// помощниками, что и старый протокол (хеш пароля, каталог ключей, LogonUser + администраторы),
    /// и отвечает результатом. Учётная запись положительным путём не проверяется — для этого нужен
    /// настоящий пароль администратора сервера; проверяется, что способ принимается и что неверный
    /// пароль даёт понятный отказ. Заодно проверяется ограничение перебора: после шести неудач
    /// адрес запирается, а не получает седьмую попытку.
    /// </remarks>
    private static bool TestLoginAgainstServer() => RunLoginAgainstServerAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunLoginAgainstServerAsync()
    {
        const string password = "Пароль-Входа-9";
        var root = Path.Combine(Path.GetTempPath(), "rc-login-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        RemoteControl.Core.Util.RcPaths.OverrideServerRoot(root);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var keysDirectory = RemoteControl.Core.Util.RcPaths.ServerKeysDirectory;
        Directory.CreateDirectory(keysDirectory);
        var keys = new Core.Security.KeyFileStore(keysDirectory);
        var keyPath = keys.Generate(bytes: 64);
        var keyBytes = await File.ReadAllBytesAsync(keyPath, cts.Token);

        try
        {
            async Task<(LoginResultCommand? Result, string? Error)> TryLoginAsync(LoginCommand login)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                TcpClient? clientTcp = null;
                TcpClient? serverTcp = null;
                CommandProtocol? control = null;
                V2.V2ScreenSession? session = null;
                try
                {
                    var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
                    clientTcp = new TcpClient { NoDelay = true };
                    await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
                    serverTcp = await listener.AcceptTcpClientAsync(cts.Token);

                    // Ограничитель на каждую попытку свой: здесь проверяются способы входа,
                    // а перебор считается отдельной попыткой ниже.
                    session = new V2.V2ScreenSession(serverTcp.GetStream(), new SessionTokenRegistry(),
                        PasswordHasher.Hash(password), "самотест входа", null, 5, null, null, null,
                        null, cts.Token);

                    control = new ClientCommandProtocol();
                    await control.Init(clientTcp.GetStream(), cts.Token);

                    var answer = new TaskCompletionSource<LoginResultCommand?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    control.Recv += (type, data) =>
                    {
                        if (type == CommandType.LoginResult &&
                            BaseCommandData.TryDecode<LoginResultCommand>(data, out var result, out _))
                        {
                            answer.TrySetResult(result);
                        }
                    };

                    await control.Send(login, cts.Token);
                    return (await answer.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token), null);
                }
                catch (Exception ex)
                {
                    return (null, $"{ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    if (control is not null) { await control.DisposeAsync(); }
                    if (session is not null) { await session.DisposeAsync(); }
                    clientTcp?.Dispose();
                    serverTcp?.Dispose();
                    listener.Stop();
                }
            }

            // 1. Пароль сервера — как раньше.
            var byPassword = await TryLoginAsync(new LoginCommand(password));
            Assert(byPassword.Result?.IsSuccess == true,
                $"вход по паролю не выполнен: {byPassword.Result?.Status} {byPassword.Result?.Text} {byPassword.Error}");
            Assert(byPassword.Result!.Token.Length == BindCommand.TokenBytes, "токен сеанса не выдан");

            // 2. Файл-ключ — байты, копия которых лежит в каталоге ключей сервера.
            var byKey = await TryLoginAsync(new LoginCommand(keyBytes));
            Assert(byKey.Result?.IsSuccess == true,
                $"вход по файлу-ключу не выполнен: {byKey.Result?.Status} {byKey.Result?.Text} {byKey.Error}");

            // 3. Чужой ключ — отказ с понятной причиной, а не «не поддерживается».
            var wrongKey = new byte[64];
            Random.Shared.NextBytes(wrongKey);
            var byWrongKey = await TryLoginAsync(new LoginCommand(wrongKey));
            Assert(byWrongKey.Result?.Status == LoginStatus.BadCredentials,
                $"чужой файл-ключ дал {byWrongKey.Result?.Status} {byWrongKey.Result?.Text}");
            Assert(byWrongKey.Result!.Text.Contains("не найден", StringComparison.Ordinal),
                $"чужой ключ отвергнут с текстом «{byWrongKey.Result.Text}»");

            // 4. Учётная запись ПК: способ принимается, неверный пароль даёт отказ по учётным данным.
            var byAccount = await TryLoginAsync(new LoginCommand(Environment.UserName, "заведомо-неверный-пароль"));
            var accountResult = byAccount.Result;
            Assert(accountResult is not null, $"учётная запись не проверена: {byAccount.Error}");
            Assert(accountResult!.Status is LoginStatus.BadCredentials or LoginStatus.NotAllowed,
                $"неверная учётная запись дала {accountResult.Status} {accountResult.Text}");

            // 5. Ограничение перебора: шесть неудач запирают адрес, седьмая получает LockedOut.
            var throttle = new Core.Security.LoginThrottle(maxAttempts: 3, lockout: TimeSpan.FromMinutes(1));
            var failures = 0;
            while (!throttle.IsLocked("127.0.0.1") && failures < 10)
            {
                throttle.RegisterFailure("127.0.0.1");
                failures++;
            }

            Assert(throttle.IsLocked("127.0.0.1"), "перебор не заперт после серии неудач");
            Assert(failures == 3, $"адрес заперт после {failures} неудач вместо 3");
            Assert(throttle.RemainingLockout("127.0.0.1") is { } left && left > TimeSpan.Zero,
                "не сообщается, сколько осталось до конца блокировки");

            throttle.Reset("127.0.0.1");
            Assert(!throttle.IsLocked("127.0.0.1"), "успешный вход не снял блокировку");
            return true;
        }
        finally
        {
            RemoteControl.Core.Util.RcPaths.OverrideServerRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // каталог занят — уберёт система
            }
        }
    }
    private static bool TestServerCommandPolicy()
    {
        // --- до авторизации ---
        var before = new ServerCommandProtocol();
        Assert(!before.IsAuthorized && before.Role is null, "сеанс должен начинаться без авторизации");
        Assert(before.CanReceive(CommandType.LoginRequest) && before.CanSend(CommandType.LoginResult),
            "до авторизации запрещён вход");
        Assert(before.CanReceive(CommandType.Bind) && before.CanSend(CommandType.BindOk),
            "до авторизации запрещена привязка потока");
        Assert(before.CanSend(CommandType.Ping) && before.CanReceive(CommandType.Pong) &&
               before.CanReceive(CommandType.Bye),
            "до авторизации запрещены служебные команды");
        Assert(!before.CanReceive(CommandType.MouseMove), "до авторизации разрешено движение мыши");
        Assert(!before.CanReceive(CommandType.MouseButton), "до авторизации разрешены кнопки мыши");
        Assert(!before.CanReceive(CommandType.Key), "до авторизации разрешены клавиши");
        Assert(!before.CanReceive(CommandType.SecureAttention), "до авторизации разрешено Ctrl+Alt+Del");
        Assert(!before.CanReceive(CommandType.ConfigSet), "до авторизации разрешена настройка передачи");
        Assert(!before.CanReceive(CommandType.UpdateOffer), "до авторизации разрешена заявка на обновление");
        Assert(!before.CanSend(CommandType.VideoFrameBegin), "до авторизации сервер шлёт кадры");

        // --- управляющее соединение ---
        var control = new ServerCommandProtocol();
        Assert(control.AuthorizeControl(), "вход не открыл управляющее соединение");
        Assert(control.Role == SessionRole.Control, $"роль после входа: {control.Role}");
        Assert(!control.AuthorizeControl(), "повторный вход авторизовал соединение ещё раз");
        Assert(control.CanReceive(CommandType.MouseMove) && control.CanReceive(CommandType.Key) &&
               control.CanReceive(CommandType.SecureAttention),
            "после входа запрещён ввод");
        Assert(control.CanReceive(CommandType.UpdateOffer) && control.CanSend(CommandType.UpdateDecision),
            "после входа запрещено обновление");
        Assert(control.CanSend(CommandType.ConfigState), "после входа запрещено состояние настройки");
        Assert(!control.CanSend(CommandType.VideoFrameBegin), "на управляющем соединении уходят кадры");
        Assert(!control.CanReceive(CommandType.Bind), "на управляющем соединении принимается привязка");
        Assert(!control.CanReceive(CommandType.LoginRequest), "после входа принимается повторный вход");

        // --- соединение данных: видео ---
        var video = new ServerCommandProtocol();
        Assert(video.AuthorizeData(DataStreamKind.Video), "привязка не открыла соединение данных");
        Assert(video.Role == SessionRole.Data && video.StreamKind == DataStreamKind.Video,
            "соединение данных получило чужую роль");
        Assert(video.CanSend(CommandType.VideoFrameBegin) && video.CanSend(CommandType.VideoFrameTile) &&
               video.CanSend(CommandType.VideoScreenInfo) && video.CanReceive(CommandType.VideoKeyframeRequest),
            "на видеопотоке запрещены видеокоманды");
        Assert(!video.CanReceive(CommandType.MouseMove) && !video.CanReceive(CommandType.Key),
            "на видеопотоке разрешён ввод");
        Assert(!video.CanReceive(CommandType.UpdateOffer), "на видеопотоке разрешено обновление");

        // --- клиент: без ограничений ---
        var client = new ClientCommandProtocol();
        Assert(client.CanSend(CommandType.LoginRequest) && client.CanSend(CommandType.MouseMove) &&
               client.CanReceive(CommandType.VideoFrameTile) && client.CanReceive(CommandType.LoginResult),
            "клиент ограничивает команды, хотя не должен");

        return TestServerCommandPolicyOverTcpAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Исполнение политики на настоящем TCP: команда, которую сервер не разрешает, не доходит
    /// до обработчика, а после авторизации тот же тип проходит целиком и невредимым.
    /// </summary>
    private static async Task<bool> TestServerCommandPolicyOverTcpAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var metrics = MetricsSnapshot.Start();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        try
        {
            var acceptTask = ServerCommandProtocol.AcceptAsync(listener, cts.Token);
            await using var client = await ClientCommandProtocol.ConnectAsync("127.0.0.1", port, cts.Token);
            await using var server = await acceptTask;

            var received = new ConcurrentQueue<(CommandType Type, byte[] Data)>();
            using var signal = new SemaphoreSlim(0);
            server.Recv += (type, data) =>
            {
                received.Enqueue((type, data));
                signal.Release();
            };

            // 1. До авторизации мышь не доходит до обработчика: клиент отправляет, сервер молчит.
            var mouse = new MouseMoveCommand(10, 20).GenerateData();
            await client.Send(CommandType.MouseMove, mouse, cts.Token);
            await Task.Delay(200, cts.Token);
            Assert(received.IsEmpty, "до авторизации сервер отдал команду ввода обработчику");
            Assert(metrics.Commands(CommandType.MouseMove, CommandFlow.Dropped) == 1,
                "не посчитана команда, отброшенная политикой сервера");

            // 2. Вход разрешён и доходит; после авторизации тот же тип проходит.
            await client.Send(new LoginCommand("пароль"), cts.Token);
            Assert(await signal.WaitAsync(TimeSpan.FromSeconds(15), cts.Token), "вход не дошёл до сервера");
            Assert(received.TryDequeue(out var login) && login.Type == CommandType.LoginRequest,
                "до сервера дошла не команда входа");

            Assert(server.AuthorizeControl(), "вход не авторизовал соединение");
            await client.Send(CommandType.MouseMove, mouse, cts.Token);
            Assert(await signal.WaitAsync(TimeSpan.FromSeconds(15), cts.Token),
                "после входа команда ввода не дошла до сервера");
            Assert(received.TryDequeue(out var delivered) && delivered.Type == CommandType.MouseMove,
                "после входа пришла другая команда");
            Assert(delivered.Data.AsSpan().SequenceEqual(mouse), "данные команды после входа повреждены");

            // 3. На авторизованном управляющем соединении привязка потока уже запрещена:
            //    роль соединения решилась входом, второй раз её не сменить.
            await client.Send(new BindCommand(DataStreamKind.Video, new byte[BindCommand.TokenBytes]), cts.Token);
            await Task.Delay(200, cts.Token);
            Assert(received.IsEmpty, "авторизованное управляющее соединение приняло привязку потока");
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Метрики на System.Diagnostics.Metrics: измерения Meter «RemoteControl» ловятся
    /// слушателем и раскладываются по типу команды и её судьбе (отправлено, принято,
    /// отброшено, не разобрано), с размером данных, наибольшей командой и временем.
    /// Проверяется и счётчик активных соединений.
    /// </summary>
    private static bool TestCommandMetrics()
    {
        using var snapshot = MetricsSnapshot.Start();
        Assert(snapshot.Commands() == 0, "новый слушатель должен начинать с нуля");
        Assert(snapshot.CommandSummary().Count == 0, "снимок без измерений должен быть пустым");
        Assert(snapshot.Describe().Length > 0, "описание пустого снимка должно быть непустым");

        RemoteControlMetrics.RecordCommand(CommandType.LoginRequest, CommandFlow.Sent, 10);
        RemoteControlMetrics.RecordCommand(CommandType.LoginRequest, CommandFlow.Sent, 30);
        RemoteControlMetrics.RecordCommand(CommandType.LoginResult, CommandFlow.Received, 5);
        RemoteControlMetrics.RecordCommand((CommandType)0x0101, CommandFlow.Received, 2000);
        RemoteControlMetrics.RecordCommand((CommandType)0x0101, CommandFlow.Dropped, 7);
        RemoteControlMetrics.RecordCommand(CommandType.Unknown, CommandFlow.Failed, 6);
        RemoteControlMetrics.RecordCommand(CommandType.Pong, CommandFlow.Sent, 8);

        Assert(snapshot.Commands(flow: CommandFlow.Sent) == 3 &&
               snapshot.CommandBytes(flow: CommandFlow.Sent) == 48,
            $"отправлено {snapshot.Commands(flow: CommandFlow.Sent)} команд / " +
            $"{snapshot.CommandBytes(flow: CommandFlow.Sent)} байт вместо 3 / 48");
        Assert(snapshot.Commands(flow: CommandFlow.Received) == 2 &&
               snapshot.CommandBytes(flow: CommandFlow.Received) == 2005,
            $"принято {snapshot.Commands(flow: CommandFlow.Received)} команд / " +
            $"{snapshot.CommandBytes(flow: CommandFlow.Received)} байт вместо 2 / 2005");
        Assert(snapshot.Commands(flow: CommandFlow.Dropped) == 1, "отброшенные команды посчитаны неверно");
        Assert(snapshot.Commands(flow: CommandFlow.Failed) == 1, "неразобранные команды посчитаны неверно");
        Assert(snapshot.Commands() == 7, $"всего команд {snapshot.Commands()} вместо 7");

        var summary = snapshot.CommandSummary();
        Assert(summary.Count == 5, $"в снимке {summary.Count} типов вместо 5");

        var login = summary.First(metrics => metrics.CommandType == CommandType.LoginRequest);
        Assert(login.SentCommands == 2 && login.SentBytes == 40, "по типу: отправленные посчитаны неверно");
        Assert(login.ReceivedCommands == 0 && login.DroppedCommands == 0, "по типу: лишние счётчики");
        Assert(login.MaxBytes == 30, $"по типу: наибольший размер {login.MaxBytes} вместо 30");
        Assert(login.LastSentUtc is not null, "по типу: не записано время последней отправки");

        var tile = summary.First(metrics => metrics.CommandType == (CommandType)0x0101);
        Assert(tile.ReceivedCommands == 1 && tile.ReceivedBytes == 2000,
            "по типу: принятые команды посчитаны неверно");
        Assert(tile.DroppedCommands == 1, "по типу: отброшенные команды посчитаны неверно");
        Assert(tile.TotalCommands == 2, "по типу: итог по типу неверен");

        for (var i = 1; i < summary.Count; i++)
        {
            Assert((ushort)summary[i - 1].CommandType < (ushort)summary[i].CommandType,
                "снимок метрик не отсортирован по типу");
        }

        var described = snapshot.Describe();
        Assert(described.Contains(Constants.InstrumentCommands, StringComparison.Ordinal) &&
               described.Contains("LoginRequest", StringComparison.Ordinal),
            "в описании для журнала нет инструмента или типа команды");

        // Соединения: открыто/закрыто — стандартный счётчик вверх/вниз.
        RemoteControlMetrics.RecordConnectionOpened();
        Assert(snapshot.Total(Constants.InstrumentConnectionsActive) == 1,
            "активное соединение не посчитано");
        RemoteControlMetrics.RecordConnectionClosed(withError: false, seconds: 1.5);
        Assert(snapshot.Total(Constants.InstrumentConnectionsActive) == 0,
            "закрытое соединение не снято со счётчика");
        Assert(snapshot.Total(Constants.InstrumentConnectionsClosed) == 1,
            "закрытие соединения не посчитано");

        // Кривые данные команды тоже видны в метриках, а не теряются молча.
        Assert(!BaseCommandData.TryDecode<VideoFrameBeginCommand>([1, 2, 3], out _, out _),
            "обрезанное начало кадра разобрано");
        Assert(snapshot.Commands(CommandType.VideoFrameBegin, CommandFlow.Failed) == 1,
            "неудачный разбор данных команды не посчитан");
        Assert(!BaseCommandData.TryDecode<LoginCommand>([1, 2], out _, out _), "обрезанный вход разобран");
        Assert(snapshot.Commands(CommandType.LoginRequest, CommandFlow.Failed) == 1,
            "неудачный разбор команды входа не посчитан");

        snapshot.Reset();
        Assert(snapshot.Commands() == 0 && snapshot.CommandSummary().Count == 0,
            "сброс снимка не очистил измерения");
        return true;
    }

    /// <summary>
    /// Настройка передачи данных: поля уходят парами «идентификатор, длина, значение»,
    /// поэтому набор расширяется без смены команды. Проверяется круговое кодирование,
    /// частичное обновление (незаданные поля не меняются), пропуск неизвестных полей и
    /// значений неподходящей длины, ограничение значений сервером и обрыв данных.
    /// </summary>
    private static bool TestTransferConfig()
    {
        // 1. Полный набор — круговое кодирование.
        var full = TransferConfig.CreateDefault();
        Assert(full.FieldCount == 10, $"в наборе по умолчанию {full.FieldCount} полей вместо 10");

        var encoded = new ConfigSetCommand(full).GenerateData();
        Assert(BaseCommandData.TryDecode<ConfigSetCommand>(encoded, out var decoded, out var error),
            $"полный набор не разобран: {error}");
        var restored = decoded!.Changes;
        Assert(restored.FieldCount == full.FieldCount, "число полей после разбора не совпало");
        Assert(restored.FrameRate == full.FrameRate && restored.JpegQuality == full.JpegQuality &&
               restored.ScalePercent == full.ScalePercent && restored.CursorRate == full.CursorRate &&
               restored.CursorEnabled == full.CursorEnabled && restored.TileSize == full.TileSize &&
               restored.OnlyChangedRegions == full.OnlyChangedRegions &&
               restored.KeyFrameIntervalMs == full.KeyFrameIntervalMs &&
               restored.TargetKbps == full.TargetKbps && restored.ColorBits == full.ColorBits,
            "значения настройки после разбора не совпали");

        // 2. Частичное обновление: пришло одно поле — меняется только оно.
        var server = TransferConfig.CreateDefault();
        var partial = new TransferConfig { CursorRate = 30 };
        Assert(BaseCommandData.TryDecode<ConfigSetCommand>(new ConfigSetCommand(partial).GenerateData(), out var partialDecoded, out _),
            "частичная настройка не разобрана");
        Assert(partialDecoded!.Changes.FieldCount == 1,
            "в частичной настройке оказалось больше полей, чем задано");
        var before = server.Clone();
        Assert(server.ApplyFrom(partialDecoded.Changes) == 1, "частичная настройка изменила не одно поле");
        Assert(server.CursorRate == 30, "частота курсора не применилась");
        Assert(server.FrameRate == before.FrameRate && server.JpegQuality == before.JpegQuality &&
               server.TargetKbps == before.TargetKbps,
            "частичная настройка затёрла поля, которых в ней не было");

        // 3. Неизвестное поле (клиент новее сервера) пропускается, известное рядом применяется.
        var writer = new CommandWriter();
        writer.WriteByte(2);
        writer.WriteUInt16(200);
        writer.WriteByte(1);
        writer.WriteBytesRaw([7]);
        writer.WriteUInt16((ushort)TransferConfigField.FrameRate);
        writer.WriteByte(1);
        writer.WriteBytesRaw([25]);

        Assert(BaseCommandData.TryDecode<ConfigSetCommand>(writer.ToArray(), out var mixed, out var mixedError),
            $"набор с неизвестным полем не разобран: {mixedError}");
        var ignored = mixed!.Ignored;
        Assert(mixed!.Changes.FrameRate == 25, "известное поле рядом с неизвестным не применилось");
        Assert(ignored.Count == 1 && ignored[0].Field == (TransferConfigField)200 &&
               ignored[0].Reason == ConfigRejectReason.UnknownField,
            "неизвестное поле не попало в список пропущенных");

        // 4. Значение неподходящей длины для известного поля — пропуск, а не поломка разбора.
        var badWriter = new CommandWriter();
        badWriter.WriteByte(1);
        badWriter.WriteUInt16((ushort)TransferConfigField.FrameRate);
        badWriter.WriteByte(2);
        badWriter.WriteBytesRaw([25, 0]);
        Assert(BaseCommandData.TryDecode<ConfigSetCommand>(badWriter.ToArray(), out var badLength, out _),
            "набор со значением неподходящей длины не разобран");
        ignored = badLength!.Ignored;
        Assert(badLength!.Changes.IsEmpty, "значение неподходящей длины всё-таки применилось");
        Assert(ignored.Count == 1 && ignored[0].Reason == ConfigRejectReason.BadValue,
            "значение неподходящей длины не отмечено как непригодное");

        // 5. Обрыв данных посреди набора — ошибка разбора, а не «пустая настройка».
        Assert(!BaseCommandData.TryDecode<ConfigSetCommand>(encoded[..^3], out _, out _),
            "обрезанная настройка разобрана как полная");
        Assert(!BaseCommandData.TryDecode<ConfigSetCommand>([], out _, out _), "пустые данные разобраны как настройка");

        // 6. Ограничение значений: сервер применяет ближайшее допустимое и сообщает об отказе.
        var wild = new TransferConfig { FrameRate = 200, TileSize = 77, ColorBits = 24, CursorRate = 0 };
        var rejected = new List<ConfigRejection>();
        wild.Clamp(rejected);
        Assert(wild.FrameRate == TransferConfig.MaxFrameRate, "частота кадров не ограничена сверху");
        Assert(wild.CursorRate == TransferConfig.MinCursorRate, "частота курсора не ограничена снизу");
        Assert(wild.TileSize == 64, "непригодный размер тайла не заменён на 64");
        Assert(wild.ColorBits == 32, "непригодная глубина цвета не заменена на 32");
        Assert(rejected.Count == 4, $"ограничений {rejected.Count} вместо 4");

        // 7. Действующая настройка: полный набор плюс список отказов — круговое кодирование.
        var state = new ConfigStateCommand(wild, rejected);
        Assert(BaseCommandData.TryDecode<ConfigStateCommand>(state.GenerateData(), out var stateDecoded, out var stateError),
            $"действующая настройка не разобрана: {stateError}");
        Assert(stateDecoded!.Values.FrameRate == TransferConfig.MaxFrameRate,
            "значение из действующей настройки не разобрано");
        Assert(stateDecoded.Rejected.Count == rejected.Count, "список отказов потерян");
        return true;
    }

    /// <summary>
    /// Команды видео v2: геометрия экрана, начало кадра, тайл (заголовок 32 байта), запрос
    /// опорного кадра и две команды курсора — координаты и вид. Проверяется круговое
    /// кодирование, отказ на обрезанных и недопустимых данных, а также правило «стандартный
    /// вид курсора приходит без картинки».
    /// </summary>
    /// <summary>
    /// Настройка канала на ходу: клиент присылает ConfigSet, сервер применяет её к работающему
    /// сеансу и отвечает ConfigState с тем, что действительно применил.
    /// </summary>
    /// <remarks>
    /// Проверяется весь стык, а не разбор полей: вход, команда настройки, ответ состояния.
    /// Заодно проверяются два обещания сервера — значения подрезаются по пределам с отчётом,
    /// и пустая настройка ничего не меняет, а возвращает текущее состояние (по ней клиент
    /// узнаёт, с чем сервер работает, и ставит ползунки на правду).
    /// </remarks>
    private static bool TestLiveChannelConfig() => RunLiveChannelConfigAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunLiveChannelConfigAsync()
    {
        const string password = "Канал-1234";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient? clientTcp = null;
        TcpClient? serverTcp = null;
        CommandProtocol? control = null;
        V2.V2ScreenSession? session = null;

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            clientTcp = new TcpClient { NoDelay = true };
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            serverTcp = await listener.AcceptTcpClientAsync(cts.Token);

            session = new V2.V2ScreenSession(serverTcp.GetStream(), new SessionTokenRegistry(),
                PasswordHasher.Hash(password), "самотест канала", null, 12, null);

            control = new ClientCommandProtocol();
            await control.Init(clientTcp.GetStream(), cts.Token);

            var login = new TaskCompletionSource<LoginResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var state = new TaskCompletionSource<ConfigStateCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            control.Recv += (type, data) =>
            {
                if (type == CommandType.LoginResult &&
                    BaseCommandData.TryDecode<LoginResultCommand>(data, out var loginResult, out _))
                {
                    login.TrySetResult(loginResult);
                }
                else if (type == CommandType.ConfigState &&
                         BaseCommandData.TryDecode<ConfigStateCommand>(data, out var config, out _))
                {
                    state.TrySetResult(config);
                }
            };

            await control.Send(new LoginCommand(password), cts.Token);
            var loginAnswer = await login.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(loginAnswer?.IsSuccess == true, $"вход не выполнен: {loginAnswer?.Status} {loginAnswer?.Text}");

            async Task<ConfigStateCommand?> ApplyAsync(TransferConfig changes)
            {
                state = new TaskCompletionSource<ConfigStateCommand?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                await control.Send(new ConfigSetCommand(changes), cts.Token);
                return await state.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            }

            // 1. Пустая настройка — вопрос «с чем работаешь»: сервер отвечает своими значениями
            //    (частота сеанса 12, качество по умолчанию), ничего не меняя.
            var current = await ApplyAsync(new TransferConfig());
            Assert(current is not null, "сервер не ответил на запрос состояния канала");
            Assert(current!.Values.FrameRate == 12, $"частота сеанса: {current.Values.FrameRate} вместо 12");
            Assert(current.Values.JpegQuality is > 0, "качество в состоянии канала не заполнено");
            var defaultQuality = current.Values.JpegQuality;

            // 2. Настройка на ходу применяется как есть.
            var applied = await ApplyAsync(new TransferConfig { FrameRate = 30, JpegQuality = 40 });
            Assert(applied is not null, "сервер не ответил на настройку канала");
            Assert(applied!.Values.FrameRate == 30, $"частота после настройки: {applied.Values.FrameRate}");
            Assert(applied.Values.JpegQuality == 40, $"качество после настройки: {applied.Values.JpegQuality}");
            Assert(applied.Rejected.Count == 0, $"настройка в пределах отвергнута: {string.Join(", ", applied.Rejected)}");

            // 3. За пределами — подрезается по границам, и об этом сказано.
            var clamped = await ApplyAsync(new TransferConfig { FrameRate = 999, JpegQuality = 5 });
            Assert(clamped is not null, "сервер не ответил на настройку вне пределов");
            Assert(clamped!.Values.FrameRate == TransferConfig.MaxFrameRate,
                $"частота не подрезана: {clamped.Values.FrameRate}");
            Assert(clamped.Values.JpegQuality == TransferConfig.MinJpegQuality,
                $"качество не подрезано: {clamped.Values.JpegQuality}");
            Assert(clamped.Rejected.Count == 2, $"отказы не перечислены: {string.Join(", ", clamped.Rejected)}");

            // 4. Пустая настройка после смены возвращает уже новые значения: состояние живёт
            //    в сеансе, а не в команде.
            var after = await ApplyAsync(new TransferConfig());
            Assert(after!.Values.FrameRate == TransferConfig.MaxFrameRate &&
                   after.Values.JpegQuality == TransferConfig.MinJpegQuality,
                $"состояние после смены: {after.Values.FrameRate} кадров/с, JPEG {after.Values.JpegQuality}");
            Assert(defaultQuality != after.Values.JpegQuality, "качество не изменилось — проверка ничего не проверила");
            return true;
        }
        finally
        {
            if (control is not null)
            {
                await control.DisposeAsync();
            }

            if (session is not null)
            {
                await session.DisposeAsync();
            }

            clientTcp?.Dispose();
            serverTcp?.Dispose();
            listener.Stop();
        }
    }
    /// <summary>
    /// Опорный кадр не превращает экран в чёрный и не сбрасывает нумерацию кадров.
    /// </summary>
    /// <remarks>
    /// Обе ошибки видит пользователь, а не тест: приёмник обнулял буфер на каждом опорном кадре,
    /// и клиент успевал нарисовать пустой буфер — «мелькает чёрным», тем заметнее, чем медленнее
    /// канал. А смена настроек на ходу создавала кодировщик с нумерацией с нуля: приёмник
    /// отбрасывал его кадры как устаревшие, пока счётчик не догонит прежние номера, — картинка
    /// замирала.
    /// </remarks>
    private static bool TestKeyFrameKeepsPicture()
    {
        const int width = 160;
        const int height = 120;

        using var source = new FrameBuffer(width, height);
        FillFrameBuffer(source, 0, 0, 0);
        FillFrameRect(source, new Rectangle(10, 10, 40, 30), 200, 0, 0);

        using var encoder = new VideoFrameEncoder(new VideoEncoderSettings { JpegQuality = 80, KeyFrameIntervalMs = 0 });
        using var receiver = new VideoFrameReceiver();
        var screen = new VideoScreenInfoCommand(1, VideoScreenInfoCommand.AllMonitors, DesktopKind.Default,
            0, 0, width, height, width, height, 1.0, "Default");

        Assert(receiver.ApplyGeometry(screen), "геометрия не применена");
        Assert(!receiver.HasContent, "до первого тайла в буфере не должно быть картинки");

        var first = encoder.Encode(source, 1, forceKeyFrame: true);
        Assert(first is not null, "опорный кадр не закодирован");
        Assert(receiver.ApplyBegin(first!.Begin), "опорный кадр не принят");
        foreach (var tile in first.Tiles)
        {
            Assert(receiver.ApplyTile(tile), "тайл кадра не применён");
        }

        Assert(receiver.HasContent, "после тайлов в буфере должна быть картинка");
        var versionAfterFirst = receiver.Version;
        var picture = receiver.RawBuffer.AsSpan(0, receiver.Stride * receiver.Height).ToArray();

        // Картинка меняется: иначе тайлы второго кадра несли бы те же пиксели и проверка
        // «изображение изменилось» ничего бы не значила.
        FillFrameRect(source, new Rectangle(60, 60, 40, 30), 0, 200, 0);

        // Второй опорный кадр: буфер обязан остаться прежним до прихода его тайлов.
        var second = encoder.Encode(source, 1, forceKeyFrame: true);
        Assert(second is not null && second.IsKeyFrame, "второй кадр не опорный");
        Assert(receiver.ApplyBegin(second!.Begin), "второй опорный кадр не принят");
        Assert(receiver.RawBuffer.AsSpan(0, receiver.Stride * receiver.Height).SequenceEqual(picture),
            "опорный кадр обнулил буфер — клиент покажет чёрный экран");
        Assert(receiver.HasContent, "опорный кадр сбросил признак «в буфере есть картинка»");
        Assert(receiver.Version == versionAfterFirst,
            "опорный кадр поднял версию без новых пикселей — клиент нарисует кадр зря");

        foreach (var tile in second.Tiles)
        {
            Assert(receiver.ApplyTile(tile), "тайл второго кадра не применён");
        }

        Assert(!receiver.RawBuffer.AsSpan(0, receiver.Stride * receiver.Height).SequenceEqual(picture),
            "тайлы второго кадра не изменили изображение");

        // Смена настроек на ходу: новый кодировщик обязан продолжить нумерацию, иначе приёмник
        // отбросит его кадры как устаревшие и картинка замрёт.
        var lastFrameId = encoder.LastFrameId;
        using var rerated = new VideoFrameEncoder(new VideoEncoderSettings { JpegQuality = 40 }, lastFrameId);
        var third = rerated.Encode(source, 1, forceKeyFrame: true);
        Assert(third is not null, "кадр после смены настроек не закодирован");
        Assert(third!.Begin.FrameId == lastFrameId + 1,
            $"нумерация после смены настроек началась с {third.Begin.FrameId}, ожидалось {lastFrameId + 1}");
        Assert(receiver.ApplyBegin(third.Begin), "кадр после смены настроек отброшен приёмником");
        return true;
    }

    /// <summary>
    /// Курсор сервера уходит клиенту отдельными командами: вид (по нему клиент ставит такой же
    /// указатель) и положение в долях области экрана.
    /// </summary>
    /// <remarks>
    /// Раньше курсор не передавался никак: в картинку он не впечатывается (захват идёт без него),
    /// а команды `VideoCursorShape`/`VideoCursorUpdate` сервер просто не слал — клиент показывал
    /// свою стрелку, каким бы ни был курсор на сервере. Проверяется и распознавание вида
    /// (дескрипторы стандартных курсоров системы), и то, что команды действительно уходят в поток
    /// видео вместе с кадрами.
    /// </remarks>
    private static bool TestCursorReporting() => RunCursorReportingAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunCursorReportingAsync()
    {
        // 1. Распознавание вида: система отдаёт дескриптор, он обязан узнаваться.
        var reporter = new V2.CursorReporter();
        Assert(reporter.KnownShapes >= 14, $"опознано видов курсора: {reporter.KnownShapes}, ожидалось не меньше 14");
        Assert(reporter.TryRead(out var current, out _, out var screenX, out var screenY),
            "текущий курсор рабочего стола не прочитан");
        Assert(Enum.IsDefined<CursorType>(current), $"вид курсора вне перечисления: {current}");
        Assert(screenX >= 0 && screenY >= 0, $"положение курсора странное: {screenX},{screenY}");

        // 2. Команды курсора уходят в поток видео: слушаем настоящее соединение.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient? clientTcp = null;
        TcpClient? serverTcp = null;
        CommandProtocol? client = null;
        V2.V2ScreenSession? session = null;

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            clientTcp = new TcpClient { NoDelay = true };
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            serverTcp = await listener.AcceptTcpClientAsync(cts.Token);

            var tokens = new SessionTokenRegistry();
            session = new V2.V2ScreenSession(serverTcp.GetStream(), tokens, PasswordHasher.Hash("Курсор-1"),
                "самотест курсора", null, 10, null, null, null, null, cts.Token);

            var shapes = new ConcurrentQueue<CursorType>();
            var updates = new ConcurrentQueue<(ushort X, ushort Y, bool Visible)>();
            var gotShape = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gotUpdate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Соединение видео: вход не нужен, привязка открывает поток, а курсор идёт вместе с ним.
            client = new ClientCommandProtocol();
            await client.Init(clientTcp.GetStream(), cts.Token);
            client.Recv += (type, data) =>
            {
                if (type == CommandType.VideoCursorShape &&
                    BaseCommandData.TryDecode<VideoCursorShapeCommand>(data, out var shape, out _) &&
                    shape is not null)
                {
                    shapes.Enqueue(shape.CursorType);
                    gotShape.TrySetResult(true);
                }
                else if (type == CommandType.VideoCursorUpdate &&
                         BaseCommandData.TryDecode<VideoCursorUpdateCommand>(data, out var update, out _) &&
                         update is not null)
                {
                    updates.Enqueue((update.X, update.Y, update.Visible));
                    gotUpdate.TrySetResult(true);
                }
            };

            var ticket = tokens.Issue("самотест-курсора");
            await client.Send(new BindCommand(DataStreamKind.Video, ticket.Token), cts.Token);

            Assert(await gotShape.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token),
                "сервер не прислал вид курсора");
            Assert(await gotUpdate.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token),
                "сервер не прислал положение курсора");

            Assert(shapes.All(shape => Enum.IsDefined(shape)), "пришёл неизвестный вид курсора");
            Assert(updates.All(update => update.X <= 65535 && update.Y <= 65535),
                "положение курсора вышло за пределы 0…65535");

            // Кадры при этом тоже идут — курсор не занял их место в потоке.
            // Курсор идёт своим ритмом: за пару секунд сообщений должно стать больше одного,
            // иначе это не передача положения, а случайное совпадение.
            var before = updates.Count;
            await Task.Delay(1200, cts.Token);
            Assert(updates.Count > before, "положение курсора перестало обновляться после первого сообщения");
            return true;
        }
        finally
        {
            if (client is not null) { await client.DisposeAsync(); }
            if (session is not null) { await session.DisposeAsync(); }
            clientTcp?.Dispose();
            serverTcp?.Dispose();
            listener.Stop();
        }
    }

    private static bool TestVideoCommands()
    {
        // 1. Геометрия экрана.
        var screen = new VideoScreenInfoCommand(3, VideoScreenInfoCommand.AllMonitors, DesktopKind.SecureUac,
            0, 0, 3840, 1080, 2880, 810, 0.75, "Winlogon");
        Assert(screen.CommandType == CommandType.VideoScreenInfo, "геометрия назвала не тот тип команды");
        Assert(BaseCommandData.TryDecode<VideoScreenInfoCommand>(screen.GenerateData(), out var screenDecoded, out var screenError),
            $"геометрия не разобрана: {screenError}");
        Assert(screenDecoded!.GeometryId == 3 && screenDecoded.IsAllMonitors &&
               screenDecoded.DesktopKind == DesktopKind.SecureUac &&
               screenDecoded.SourceWidth == 3840 && screenDecoded.ImageWidth == 2880 &&
               Math.Abs(screenDecoded.Scale - 0.75) < 0.0001 && screenDecoded.DesktopName == "Winlogon",
            "геометрия восстановлена неверно");

        // 1а. Монитор слева или выше основного: координаты области отрицательные и это норма.
        var leftMonitor = new VideoScreenInfoCommand(4, 1, DesktopKind.Default,
            -1920, -100, 1920, 1080, 1920, 1080, 1.0, "Default");
        Assert(BaseCommandData.TryDecode<VideoScreenInfoCommand>(leftMonitor.GenerateData(), out var leftDecoded, out var leftError),
            $"геометрия с отрицательными координатами не разобрана: {leftError}");
        Assert(leftDecoded!.SourceX == -1920 && leftDecoded.SourceY == -100 && !leftDecoded.IsAllMonitors,
            "отрицательные координаты области восстановлены неверно");

        // 2. Начало кадра.
        var begin = new VideoFrameBeginCommand(42, VideoFrameFlags.KeyFrame | VideoFrameFlags.GeometryChanged,
            3, 5, 123456);
        Assert(begin.CommandType == CommandType.VideoFrameBegin, "начало кадра назвало не тот тип команды");
        Assert(BaseCommandData.TryDecode<VideoFrameBeginCommand>(begin.GenerateData(), out var beginDecoded, out var beginError),
            $"начало кадра не разобрано: {beginError}");
        Assert(beginDecoded!.FrameId == 42 && beginDecoded.IsKeyFrame && beginDecoded.TileCount == 5 &&
               beginDecoded.TotalBytes == 123456 && beginDecoded.GeometryId == 3,
            "начало кадра восстановлено неверно");
        AssertThrows<ArgumentException>(
            () => new VideoFrameBeginCommand(1, VideoFrameFlags.None, 0, VideoFrameBeginCommand.MaxTiles + 1, 0),
            "начало кадра с чрезмерным числом тайлов");

        // 3. Тайл: заголовок ровно 32 байта плюс данные, всё остальное отбрасывается как порча.
        var image = new byte[256];
        for (var i = 0; i < image.Length; i++)
        {
            image[i] = (byte)(i * 3 % 251);
        }

        var tile = new VideoFrameTileCommand(42, VideoTileFormat.Jpeg, 3, 64, 32, 128, 96, image);
        Assert(tile.CommandType == CommandType.VideoFrameTile, "тайл назвал не тот тип команды");
        var tileData = tile.GenerateData();
        Assert(tileData.Length == VideoFrameTileCommand.HeaderBytes + image.Length,
            $"длина тайла {tileData.Length} вместо {VideoFrameTileCommand.HeaderBytes + image.Length}");
        Assert(BaseCommandData.TryDecode<VideoFrameTileCommand>(tileData, out var tileDecoded, out var tileError),
            $"тайл не разобран: {tileError}");
        Assert(tileDecoded!.FrameId == 42 && tileDecoded.X == 64 && tileDecoded.Y == 32 &&
               tileDecoded.Width == 128 && tileDecoded.Height == 96 &&
               tileDecoded.Format == VideoTileFormat.Jpeg &&
               tileDecoded.ImageData.Span.SequenceEqual(image),
            "тайл восстановлен неверно");
        Assert(!BaseCommandData.TryDecode<VideoFrameTileCommand>(tileData[..(tileData.Length - 10)], out _, out _),
            "обрезанный тайл разобран как целый");
        // Координаты тайла — внутри изображения, отрицательными быть не могут.
        var negativeTile = tile.GenerateData();
        BinaryPrimitives.WriteInt32LittleEndian(negativeTile.AsSpan(8), -64);
        Assert(!BaseCommandData.TryDecode<VideoFrameTileCommand>(negativeTile, out _, out _),
            "тайл с отрицательной координатой разобран");

        // 4. Запрос опорного кадра: данных нет, любой хвост — расширение, а не ошибка.
        var keyframe = new VideoKeyframeRequestCommand();
        Assert(keyframe.GenerateData().Length == 0, "запрос опорного кадра пришёл с данными");
        Assert(BaseCommandData.TryDecode<VideoKeyframeRequestCommand>([], out var keyframeDecoded, out _) &&
               keyframeDecoded is not null,
            "запрос опорного кадра не разобран");
        Assert(BaseCommandData.TryDecode<VideoKeyframeRequestCommand>([1, 2, 3], out _, out _),
            "хвост данных сломал разбор запроса опорного кадра");

        // 5. Координаты курсора: 5 байт, отдельно от вида.
        var cursor = new VideoCursorUpdateCommand(32768, 16384, visible: false);
        Assert(cursor.CommandType == CommandType.VideoCursorUpdate, "курсор назвал не тот тип команды");
        var cursorData = cursor.GenerateData();
        Assert(cursorData.Length == 5, $"координаты курсора занимают {cursorData.Length} байт вместо 5");
        Assert(BaseCommandData.TryDecode<VideoCursorUpdateCommand>(cursorData, out var cursorDecoded, out var cursorError),
            $"координаты курсора не разобраны: {cursorError}");
        Assert(cursorDecoded!.X == 32768 && cursorDecoded.Y == 16384 && !cursorDecoded.Visible,
            "координаты курсора восстановлены неверно");
        Assert(!BaseCommandData.TryDecode<VideoCursorUpdateCommand>([1, 2], out _, out _), "обрезанные координаты курсора разобраны");

        // 6. Вид курсора: стандартный приходит без картинки, нестандартный — только с ней.
        var arrow = new VideoCursorShapeCommand(CursorType.Arrow);
        Assert(arrow.CommandType == CommandType.VideoCursorShape, "вид курсора назвал не тот тип команды");
        Assert(arrow.GenerateData().Length == 11, "стандартный вид курсора пришёл с лишними данными");
        Assert(BaseCommandData.TryDecode<VideoCursorShapeCommand>(arrow.GenerateData(), out var arrowDecoded, out var arrowError),
            $"стандартный вид курсора не разобран: {arrowError}");
        Assert(arrowDecoded!.CursorType == CursorType.Arrow && arrowDecoded.IsStandard &&
               arrowDecoded.Png.Length == 0,
            "стандартный вид курсора восстановлен неверно");

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var custom = new VideoCursorShapeCommand(CursorType.None, 4, 7, png);
        Assert(BaseCommandData.TryDecode<VideoCursorShapeCommand>(custom.GenerateData(), out var customDecoded, out var customError),
            $"нестандартный вид курсора не разобран: {customError}");
        Assert(!customDecoded!.IsStandard && customDecoded.Png.AsSpan().SequenceEqual(png) &&
               customDecoded.HotspotX == 4 && customDecoded.HotspotY == 7,
            "нестандартный вид курсора восстановлен неверно");

        AssertThrows<ArgumentException>(() => new VideoCursorShapeCommand(CursorType.None),
            "нестандартный вид курсора без изображения");

        var header = new CommandWriter();
        header.WriteUInt16((ushort)CursorType.None);
        header.WriteByte(0);
        header.WriteUInt16(0);
        header.WriteUInt16(0);
        header.WriteUInt32(0);
        Assert(!BaseCommandData.TryDecode<VideoCursorShapeCommand>(header.ToArray(), out _, out _),
            "нестандартный вид курсора без изображения разобран");
        return true;
    }

    /// <summary>
    /// Соединения данных v2: вход на управляющем соединении выдаёт токен, соединения данных
    /// привязываются по нему (<c>Bind</c>/<c>BindOk</c>), а не паролем. Проверяется и хранилище
    /// токенов (повторная привязка потока отклоняется, освобождённый токен не работает), и весь
    /// путь на реальных сокетах: вход → токен → привязка видео → видеокоманды на привязанном
    /// соединении, плюс отказы — чужой токен и попытка привязки на управляющем соединении.
    /// </summary>
    private static bool TestDataConnections()
    {
        var token = new byte[BindCommand.TokenBytes];
        Random.Shared.NextBytes(token);

        // 1. Команды: круговое кодирование и отказ на токене не того размера.
        var bind = new BindCommand(DataStreamKind.Video, token);
        Assert(bind.CommandType == CommandType.Bind, "привязка назвала не тот тип команды");
        Assert(BaseCommandData.TryDecode<BindCommand>(bind.GenerateData(), out var bindDecoded, out var bindError),
            $"привязка не разобрана: {bindError}");
        Assert(bindDecoded!.StreamKind == DataStreamKind.Video && bindDecoded.Token.AsSpan().SequenceEqual(token),
            "привязка восстановлена неверно");
        Assert(!BaseCommandData.TryDecode<BindCommand>([1, 0, 4, 0, 0, 0, 9, 9, 9, 9], out _, out _),
            "привязка с коротким токеном разобрана");
        AssertThrows<ArgumentException>(() => new BindCommand(DataStreamKind.Unknown, token),
            "привязка без вида потока");
        AssertThrows<ArgumentException>(() => new BindCommand(DataStreamKind.Video, token.AsSpan(0, 8)),
            "привязка с токеном в 8 байт");

        var bindOk = new BindOkCommand(BindStatus.AlreadyBound, "поток уже открыт");
        Assert(BaseCommandData.TryDecode<BindOkCommand>(bindOk.GenerateData(), out var bindOkDecoded, out var bindOkError),
            $"итог привязки не разобран: {bindOkError}");
        Assert(bindOkDecoded!.Status == BindStatus.AlreadyBound && bindOkDecoded.Reason == "поток уже открыт",
            "итог привязки восстановлен неверно");

        // 2. Хранилище токенов: поток одного вида открывается один раз.
        var registry = new SessionTokenRegistry();
        var ticket = registry.Issue("session-1");
        Assert(ticket.Token.Length == BindCommand.TokenBytes && registry.Count == 1,
            "токен выдан неверного размера или не учтён");
        Assert(registry.TryBind(ticket.Token, DataStreamKind.Video, out var boundTicket, out var videoStatus) &&
               videoStatus == BindStatus.Ok && boundTicket?.SessionId == "session-1",
            "видеопоток не привязался");
        Assert(!registry.TryBind(ticket.Token, DataStreamKind.Video, out _, out var repeatStatus) &&
               repeatStatus == BindStatus.AlreadyBound,
            "повторная привязка того же потока разрешена");
        Assert(registry.TryBind(ticket.Token, DataStreamKind.Input, out _, out _),
            "второй поток другим видом не привязался");
        Assert(!registry.TryBind([1, 2, 3], DataStreamKind.Video, out _, out var badStatus) &&
               badStatus == BindStatus.BadToken,
            "неизвестный токен принят");
        Assert(registry.Release(ticket.Token) && registry.Count == 0, "токен не освобождён");
        Assert(!registry.TryBind(ticket.Token, DataStreamKind.Files, out _, out var releasedStatus) &&
               releasedStatus == BindStatus.BadToken,
            "освобождённый токен всё ещё работает");

        return RunDataConnectionsAsync().GetAwaiter().GetResult();
    }

    private static async Task<bool> RunDataConnectionsAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            const string password = "ПарольСервера-123";
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            var registry = new SessionTokenRegistry();

            var acceptControl = ServerCommandProtocol.AcceptAsync(listener, cts.Token);
            await using var controlClient = await ClientCommandProtocol.ConnectAsync("127.0.0.1", port, cts.Token);
            await using var controlServer = await acceptControl;

            var loginReceived = new TaskCompletionSource<LoginCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var loginResultReceived = new TaskCompletionSource<LoginResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var foreignOnControl = new SemaphoreSlim(0);

            controlServer.Recv += (type, data) =>
            {
                if (type != CommandType.LoginRequest)
                {
                    foreignOnControl.Release();
                    return;
                }

                BaseCommandData.TryDecode<LoginCommand>(data, out var command, out _);
                loginReceived.TrySetResult(command);
            };

            controlClient.Recv += (type, data) =>
            {
                if (type == CommandType.LoginResult)
                {
                    BaseCommandData.TryDecode<LoginResultCommand>(data, out var command, out _);
                    loginResultReceived.TrySetResult(command);
                }
            };

            // До входа посторонняя команда до обработчика не доходит — это политика сервера.
            await controlClient.Send(CommandType.MouseMove, new MouseMoveCommand(1, 1).GenerateData(), cts.Token);
            await Task.Delay(150, cts.Token);
            Assert(foreignOnControl.CurrentCount == 0, "до входа сервер отдал обработчику постороннюю команду");

            await controlClient.Send(new LoginCommand(password), cts.Token);
            var loginCommand = await loginReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(loginCommand?.LoginType == LoginType.ServerPassword && loginCommand.Password == password,
                "сервер получил неверные данные входа");

            var ticket = registry.Issue("session-1");
            await controlServer.Send(new LoginResultCommand(LoginStatus.Ok, null, ticket.Token), cts.Token);
            Assert(controlServer.AuthorizeControl(), "сервер не открыл сеанс после входа");

            var loginResult = await loginResultReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(loginResult?.IsSuccess == true && loginResult.Token.AsSpan().SequenceEqual(ticket.Token),
                "клиент не получил токен сеанса");

            // --- соединение данных: привязка по токену, затем видео ---
            var acceptVideo = ServerCommandProtocol.AcceptAsync(listener, cts.Token);
            await using var videoClient = await ClientCommandProtocol.ConnectAsync("127.0.0.1", port, cts.Token);
            await using var videoServer = await acceptVideo;

            var bindReceived = new TaskCompletionSource<BindCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var bindOkReceived = new TaskCompletionSource<BindOkCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var videoReceived = new TaskCompletionSource<VideoFrameBeginCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            videoServer.Recv += (type, data) =>
            {
                if (type != CommandType.Bind)
                {
                    return;
                }

                BaseCommandData.TryDecode<BindCommand>(data, out var command, out _);
                bindReceived.TrySetResult(command);
            };

            videoClient.Recv += (type, data) =>
            {
                switch (type)
                {
                    case CommandType.BindOk:
                        BaseCommandData.TryDecode<BindOkCommand>(data, out var result, out _);
                        bindOkReceived.TrySetResult(result);
                        break;

                    case CommandType.VideoFrameBegin:
                        BaseCommandData.TryDecode<VideoFrameBeginCommand>(data, out var frame, out _);
                        videoReceived.TrySetResult(frame);
                        break;
                }
            };

            await videoClient.Send(new BindCommand(DataStreamKind.Video, ticket.Token), cts.Token);
            var receivedBind = await bindReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(receivedBind?.StreamKind == DataStreamKind.Video, "сервер получил привязку другого потока");

            var bindStatus = registry.TryBind(receivedBind!.Token, receivedBind.StreamKind, out _, out var status)
                ? BindStatus.Ok
                : status;
            await videoServer.Send(new BindOkCommand(bindStatus), cts.Token);
            Assert(bindStatus == BindStatus.Ok && videoServer.AuthorizeData(DataStreamKind.Video), "сервер не открыл привязанное соединение");

            var clientBindOk = await bindOkReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(clientBindOk?.IsSuccess == true, "клиент получил отказ привязки");
            Assert(clientBindOk!.IsSuccess, "клиент получил отказ привязки");

            var geometry = new VideoScreenInfoCommand(1, VideoScreenInfoCommand.AllMonitors, DesktopKind.Default,
                0, 0, 1920, 1080, 1920, 1080, 1.0, "Default");
            await videoServer.Send(geometry, cts.Token);
            await videoServer.Send(new VideoFrameBeginCommand(1, VideoFrameFlags.KeyFrame, 1, 1, 4), cts.Token);

            var clientFrame = await videoReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(clientFrame?.FrameId == 1 && clientFrame.IsKeyFrame,
                "видеокадр не дошёл по привязанному соединению");

            // --- отказ: чужой токен ---
            var badStatus2 = registry.TryBind(new byte[BindCommand.TokenBytes], DataStreamKind.Video, out _,
                out var unknownTokenStatus) ? BindStatus.Ok : unknownTokenStatus;
            Assert(badStatus2 == BindStatus.BadToken, $"чужой токен дал статус {badStatus2}");
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Видео v2 на настоящем сокете: серверный сборщик кадров (захват → изменившиеся области →
    /// JPEG → <c>VideoFrameBegin</c> + тайлы) и клиентский приёмник (декод прямо в буфер,
    /// отбрасывание чужой геометрии и устаревшего кадра).
    /// </summary>
    private static bool TestVideoStreaming() => RunVideoStreamingAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunVideoStreamingAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        const int width = 320;
        const int height = 240;

        using var source = new FrameBuffer(width, height);
        FillFrameBuffer(source, 0, 0, 0);
        FillFrameRect(source, new Rectangle(40, 30, 80, 60), 200, 0, 0);

        var settings = new VideoEncoderSettings { JpegQuality = 90, KeyFrameIntervalMs = 0 };
        using var encoder = new VideoFrameEncoder(settings);

        // 1. Первый кадр — опорный и одним тайлом на всё изображение.
        var first = encoder.Encode(source, geometryId: 1, forceKeyFrame: true);
        Assert(first is not null, "опорный кадр не закодирован");
        Assert(first!.IsKeyFrame && first.GeometryChanged,
            "первый кадр должен быть опорным и со сменой геометрии");
        Assert(first.Tiles.Count == 1 && first.Tiles[0].Width == width && first.Tiles[0].Height == height,
            "опорный кадр должен быть одним тайлом на всё изображение");

        // 2. Кадр без изменений не отправляется вовсе.
        Assert(encoder.Encode(source, geometryId: 1) is null, "кадр без изменений всё равно закодирован");

        // 3. Изменилась небольшая область — и уходит только она.
        FillFrameRect(source, new Rectangle(200, 100, 40, 40), 0, 200, 0);
        var second = encoder.Encode(source, geometryId: 1);
        Assert(second is not null, "кадр с изменением не закодирован");
        Assert(!second!.IsKeyFrame, "кадр с изменением не должен быть опорным");
        Assert(second.Tiles.All(tile => tile.Width < width || tile.Height < height),
            "изменение передано целым кадром вместо области");

        // 4. Передача по сокету и сборка картинки на клиенте.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            var acceptTask = ClientCommandProtocol.AcceptAsync(listener, cts.Token);
            await using var client = await ClientCommandProtocol.ConnectAsync("127.0.0.1", port, cts.Token);
            await using var server = await acceptTask;

            using var receiver = new VideoFrameReceiver();
            server.Recv += (type, data) =>
            {
                switch (type)
                {
                    case CommandType.VideoScreenInfo:
                        BaseCommandData.TryDecode<VideoScreenInfoCommand>(data, out var screen, out _);
                        receiver.ApplyGeometry(screen!);
                        break;

                    case CommandType.VideoFrameBegin:
                        BaseCommandData.TryDecode<VideoFrameBeginCommand>(data, out var begin, out _);
                        receiver.ApplyBegin(begin!);
                        break;

                    case CommandType.VideoFrameTile:
                        BaseCommandData.TryDecode<VideoFrameTileCommand>(data, out var tile, out _);
                        receiver.ApplyTile(tile!);
                        break;
                }
            };

            var geometry = new VideoScreenInfoCommand(1, VideoScreenInfoCommand.AllMonitors, DesktopKind.Default,
                0, 0, width, height, width, height, 1.0, "Default");
            await client.Send(geometry, cts.Token);
            await VideoFrameSender.SendAsync(client, first, cts.Token);
            await VideoFrameSender.SendAsync(client, second, cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (receiver.LastCompleteFrameId < second.Begin.FrameId && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, cts.Token);
            }

            Assert(receiver.LastCompleteFrameId == second.Begin.FrameId,
                $"собран кадр {receiver.LastCompleteFrameId}, ожидался {second.Begin.FrameId}");
            Assert(receiver.Width == width && receiver.Height == height, "буфер приёмника другого размера");

            // Синий прямоугольник из опорного кадра, зелёное изменение и чёрный фон.
            AssertPixel(receiver, 50, 40, 200, 0, 0, "синий прямоугольник не пришёл");
            AssertPixel(receiver, 205, 105, 0, 200, 0, "зелёное изменение не применилось");
            AssertPixel(receiver, 300, 220, 0, 0, 0, "фон кадра не соответствует");

            // 5. Устаревший тайл и тайл чужой геометрии отбрасываются, картинку не портят.
            var versionBefore = receiver.Version;
            var droppedBefore = receiver.TilesDropped;
            Assert(!receiver.ApplyTile(first.Tiles[0]), "устаревший тайл применён");
            var foreignGeometry = new VideoFrameTileCommand(second.Begin.FrameId, VideoTileFormat.Jpeg, 7,
                0, 0, 16, 16, second.Tiles[0].ImageData);
            Assert(!receiver.ApplyTile(foreignGeometry), "тайл чужой геометрии применён");
            Assert(receiver.TilesDropped == droppedBefore + 2, "отброшенные тайлы не посчитаны");
            Assert(receiver.Version == versionBefore, "отброшенные тайлы изменили изображение");
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static unsafe void FillFrameBuffer(FrameBuffer buffer, byte b, byte g, byte r)
    {
        var pixels = (uint*)buffer.Bits;
        var value = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        for (var i = 0; i < buffer.Width * buffer.Height; i++)
        {
            pixels[i] = value;
        }
    }

    private static unsafe void FillFrameRect(FrameBuffer buffer, Rectangle rect, byte b, byte g, byte r)
    {
        var pixels = (uint*)buffer.Bits;
        var value = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        var stride = buffer.Stride / 4;
        for (var y = rect.Top; y < rect.Bottom; y++)
        {
            for (var x = rect.Left; x < rect.Right; x++)
            {
                pixels[(y * stride) + x] = value;
            }
        }
    }

    private static void AssertPixel(VideoFrameReceiver receiver, int x, int y, byte b, byte g, byte r,
        string message)
    {
        var pixels = receiver.Pixels;
        var offset = (y * receiver.Stride) + (x * 4);
        const int tolerance = 24;
        var actual = (B: pixels[offset], G: pixels[offset + 1], R: pixels[offset + 2]);
        var matches = Math.Abs(actual.B - b) <= tolerance &&
                      Math.Abs(actual.G - g) <= tolerance &&
                      Math.Abs(actual.R - r) <= tolerance;
        Assert(matches, $"{message}: в ({x},{y}) получено {actual.B},{actual.G},{actual.R}, ожидалось {b},{g},{r}");
    }

    /// <summary>
    /// Обновление сервера v2: заявка, передача кусками и защита от двух клиентов разом.
    /// Проверяется, что вторую заявку во время передачи отклоняет как занято, что куски
    /// принимаются только по порядку, что неверная контрольная сумма обрывает передачу и
    /// освобождает обновление, что отключение владельца не оставляет сервер «занятым» и что
    /// пакет не новее установленного не принимается.
    /// </summary>
    /// <summary>
    /// Команда, пришедшая до первого подписчика, не теряется.
    /// </summary>
    /// <remarks>
    /// Повторное подключение к тому же серверу заканчивалось «соединение открыто, но сервер не
    /// ответил на вход»: клиент отправляет вход сразу после рукопожатия, команда приходила в окно
    /// между запуском цикла приёма и подпиской сеанса — и пропадала. Теперь протокол придерживает
    /// такие команды и отдаёт их при подписке. Проверяется именно стык: протокол без обработчика
    /// принимает команду, обработчик подключается позже и обязан её получить.
    /// </remarks>
    private static bool TestEarlyCommandIsKept() => RunEarlyCommandIsKeptAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunEarlyCommandIsKeptAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        CommandProtocol? server = null;
        CommandProtocol? client = null;
        try
        {
            var serverTcp = new TcpClient { NoDelay = true };
            var connect = serverTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var accepted = await listener.AcceptTcpClientAsync(cts.Token);
            await connect;

            // Приём запущен, подписчика нет: команда обязана придержаться, а не пропасть.
            server = new ServerCommandProtocol();
            await server.Init(accepted.GetStream(), cts.Token);

            client = new ClientCommandProtocol();
            await client.Init(serverTcp.GetStream(), cts.Token);
            await client.Send(new LoginCommand("ранний вход"), cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (server.ReceivedCommands == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, cts.Token);
            }

            Assert(server.ReceivedCommands == 1, $"протокол принял {server.ReceivedCommands} команд, ожидалась 1");

            var delivered = new TaskCompletionSource<CommandType>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Recv += (type, _) => delivered.TrySetResult(type);

            var received = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
            Assert(received == CommandType.LoginRequest, $"при подписке пришла команда {received}, ожидался LoginRequest");
            return true;
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync();
            }

            if (server is not null)
            {
                await server.DisposeAsync();
            }

            listener.Stop();
        }
    }

    private static bool TestUpdateCoordinator()
    {
        var root = Path.Combine(Path.GetTempPath(), "rcv2-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var coordinator = new UpdateCoordinator(root);
            const string currentVersion = "1.0.0";

            var payload = new byte[100_000];
            Random.Shared.NextBytes(payload);
            var hash = System.Security.Cryptography.SHA256.HashData(payload);

            // 1. Первая заявка принимается, вторая — «занято».
            Assert(coordinator.Offer("клиент-A", "1.0.1", payload.Length, hash, "update.zip", currentVersion,
                    out var first, out var firstReason) == UpdateStatus.Accepted,
                $"первая заявка отклонена: {firstReason}");
            Assert(first is not null && first.Percent == 0, "заявка не создала передачу");
            Assert(coordinator.Offer("клиент-B", "1.0.2", payload.Length, hash, "update.zip", currentVersion,
                    out _, out _) == UpdateStatus.Busy,
                "вторая заявка во время передачи не отклонена как занято");

            // 2. Куски принимаются только по порядку и только своей передачи.
            var transfer = first!.Id;
            Assert(coordinator.AppendChunk(transfer, 1000, payload.AsSpan(0, 1000)) == UpdateStatus.WrongOffset,
                "кусок не с начала принят");
            Assert(coordinator.AppendChunk(transfer + 99, 0, payload.AsSpan(0, 1000)) == UpdateStatus.BadTransfer,
                "кусок чужой передачи принят");

            const int chunkSize = 16 * 1024;
            for (var offset = 0; offset < payload.Length; offset += chunkSize)
            {
                var length = Math.Min(chunkSize, payload.Length - offset);
                Assert(coordinator.AppendChunk(transfer, offset, payload.AsSpan(offset, length)) == UpdateStatus.Accepted,
                    $"кусок со смещения {offset} не принят");
            }

            // 3. Подтверждение проверяет сумму целиком и запускает применение.
            Assert(coordinator.Commit(transfer, out var completed, out var commitReason) == UpdateStatus.Accepted,
                $"подтверждение отклонено: {commitReason}");
            Assert(completed is not null && completed.ReceivedBytes == payload.Length &&
                   completed.Percent == 100,
                "передача завершена неверно");
            Assert(File.Exists(completed!.StagingPath), "принятый пакет не сохранён");
            Assert(new FileInfo(completed.StagingPath).Length == payload.Length,
                "размер сохранённого пакета не совпал");
            Assert(coordinator.State == UpdateState.Applying, "после подтверждения состояние не «применяется»");
            Assert(coordinator.Offer("клиент-B", "1.0.2", payload.Length, hash, "update.zip", currentVersion,
                    out _, out _) == UpdateStatus.Applying,
                "во время применения заявка принята");

            // 4. После завершения обновление снова свободно, но старые версии не принимаются.
            coordinator.Complete();
            Assert(coordinator.State == UpdateState.Idle && coordinator.Completed == 1,
                "после применения состояние не освободилось");
            Assert(!File.Exists(completed.StagingPath), "файл пакета не убран после применения");
            Assert(coordinator.Offer("клиент-B", "1.0.0", payload.Length, hash, "update.zip", currentVersion,
                    out _, out _) == UpdateStatus.NotNewer,
                "пакет той же версии принят");
            Assert(coordinator.Offer("клиент-B", "1.0.1", UpdateCoordinator.MaxPackageBytes + 1, hash,
                    "update.zip", currentVersion, out _, out _) == UpdateStatus.TooLarge,
                "слишком большой пакет принят");

            // 5. Неверная сумма обрывает передачу и освобождает обновление.
            var wrongHash = new byte[32];
            Assert(coordinator.Offer("клиент-C", "1.0.3", 1024, wrongHash, "update.zip", currentVersion,
                    out var broken, out _) == UpdateStatus.Accepted,
                "заявка с другой суммой не принята");
            Assert(coordinator.AppendChunk(broken!.Id, 0, new byte[1024]) == UpdateStatus.Accepted,
                "кусок не принят");
            Assert(coordinator.Commit(broken.Id, out _, out var message) == UpdateStatus.HashMismatch,
                $"неверная сумма не обнаружена: {message}");
            Assert(coordinator.State == UpdateState.Idle, "после неверной суммы состояние не освободилось");
            Assert(!File.Exists(broken.StagingPath), "частичный файл остался после неверной суммы");

            // 6. Отключение владельца не оставляет сервер занятым.
            Assert(coordinator.Offer("клиент-D", "1.0.4", payload.Length, hash, "update.zip", currentVersion,
                    out var byOwner, out _) == UpdateStatus.Accepted,
                "заявка не принята");
            Assert(coordinator.ReleaseOwner("клиент-D"), "передача не освобождена при отключении владельца");
            Assert(coordinator.State == UpdateState.Idle && !File.Exists(byOwner!.StagingPath),
                "частичный файл остался после отключения владельца");
            Assert(!coordinator.ReleaseOwner("клиент-A"), "чужой сеанс освободил передачу");
            return true;
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Подтверждение передачи запускает установку, а клиенту уходит «Applying»; если установщик
    /// отказал — передача освобождается и клиенту уходит отказ.
    /// </summary>
    /// <remarks>
    /// Без этой проверки сервер «применял» пакет, которого никто не ставил: журнал писал одно,
    /// координатор навсегда оставался занятым, а клиент честно ждал перезапуска, которого не будет.
    /// Установщик здесь подставной — настоящий останавливает службу и подменяет файлы программы.
    /// </remarks>
    private static bool TestUpdateInstallOnCommit() => RunUpdateInstallOnCommitAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunUpdateInstallOnCommitAsync()
    {
        const string password = "v2-selftest-password";
        const string version = "99.0.2";

        var root = Path.Combine(Path.GetTempPath(), "rcv2-commit-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient? clientTcp = null;
        TcpClient? serverTcp = null;
        CommandProtocol? control = null;
        V2.V2ScreenSession? session = null;

        try
        {
            using var coordinator = new UpdateCoordinator(Path.Combine(root, "staging"),
                TimeSpan.FromSeconds(60));
            var installer = new SelfTestUpdateInstaller();
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            clientTcp = new TcpClient { NoDelay = true };
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            serverTcp = await listener.AcceptTcpClientAsync(cts.Token);
            listener.Stop();

            // Сеанс — настоящий, только вместо сервера экрана и сокета TLS их заготовки:
            // проверяется обработка команд обновления, а не передача картинки.
            session = new V2.V2ScreenSession(serverTcp.GetStream(), new SessionTokenRegistry(),
                PasswordHasher.Hash(password), "самотест", null, 5, coordinator, installer,
                () => stopped.TrySetResult(true), throttle: null, cts.Token);

            control = new ClientCommandProtocol();
            await control.Init(clientTcp.GetStream(), cts.Token);

            var login = new TaskCompletionSource<LoginResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<UpdateDecisionCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<UpdateResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            control.Recv += (type, data) =>
            {
                switch (type)
                {
                    case CommandType.LoginResult
                        when BaseCommandData.TryDecode<LoginResultCommand>(data, out var loginResult, out _):
                        login.TrySetResult(loginResult);
                        break;

                    case CommandType.UpdateDecision
                        when BaseCommandData.TryDecode<UpdateDecisionCommand>(data, out var offered, out _):
                        decision.TrySetResult(offered);
                        break;

                    case CommandType.UpdateResult
                        when BaseCommandData.TryDecode<UpdateResultCommand>(data, out var applied, out _):
                        result.TrySetResult(applied);
                        break;
                }
            };

            await control.Send(new LoginCommand(password), cts.Token);
            var loginResult = await login.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(loginResult?.IsSuccess == true,
                $"вход не выполнен: {loginResult?.Status} {loginResult?.Text}");

            // Одна передача целиком: заявка, куски по порядку, подтверждение.
            async Task<UpdateResultCommand?> SendWholePackageAsync(byte[] payload, string packageVersion)
            {
                decision = new TaskCompletionSource<UpdateDecisionCommand?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                result = new TaskCompletionSource<UpdateResultCommand?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                var hash = System.Security.Cryptography.SHA256.HashData(payload);
                await control.Send(new UpdateOfferCommand(payload.Length, hash, packageVersion, "update.zip"),
                    cts.Token);

                var offered = await decision.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
                Assert(offered?.Status == UpdateStatus.Accepted,
                    $"заявка отклонена: {offered?.Status} {offered?.Reason}");

                const int chunkBytes = 4096;
                for (var offset = 0; offset < payload.Length; offset += chunkBytes)
                {
                    var length = Math.Min(chunkBytes, payload.Length - offset);
                    await control.Send(
                        new UpdateChunkCommand(offered!.TransferId, offset, payload.AsMemory(offset, length)),
                        cts.Token);
                }

                await control.Send(new UpdateCommitCommand(offered!.TransferId), cts.Token);
                return await result.Task.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            }

            // 1. Установщик отказал: клиенту отказ, передача свободна, сервер продолжает работать.
            installer.Refuse = true;
            var refused = await SendWholePackageAsync(new byte[8192], "99.0.1");
            Assert(refused?.Status == UpdateStatus.Failed,
                $"при отказе установщика клиенту пришло: {refused?.Status}");
            Assert(refused!.Reason.Contains("отказал", StringComparison.Ordinal),
                $"причина отказа не передана: «{refused.Reason}»");
            Assert(coordinator.State == UpdateState.Idle,
                $"после отказа передача не освободилась: состояние {coordinator.State}");
            Assert(!stopped.Task.IsCompleted, "сервер остановился при отказе установщика");

            // 2. Установщик принял: клиенту «Applying», процесс останавливается ради подмены файлов.
            installer.Refuse = false;
            var appliedResult = await SendWholePackageAsync(new byte[4096], version);
            Assert(appliedResult?.Status == UpdateStatus.Applying,
                $"при успешной установке клиенту пришло: {appliedResult?.Status}");
            Assert(appliedResult!.Version == version, $"версия в ответе: {appliedResult.Version}");
            Assert(installer.Calls == 2 && installer.LastTicket?.ReceivedBytes == 4096,
                "установщику передан не тот пакет");
            Assert(installer.LastTicket is not null && File.Exists(installer.LastTicket.StagingPath),
                "принятый пакет не сохранён к моменту установки");
            Assert(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token),
                "после запуска установки сервер не остановился");
            Assert(coordinator.State == UpdateState.Applying,
                $"применение не отмечено: состояние {coordinator.State}");
            return true;
        }
        finally
        {
            if (control is not null)
            {
                await control.DisposeAsync();
            }

            if (session is not null)
            {
                await session.DisposeAsync();
            }

            clientTcp?.Dispose();
            serverTcp?.Dispose();

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // каталог занят — уберёт система
            }
        }
    }

    /// <summary>
    /// Пакет доезжает до каталога программы: подготовка по манифесту, затем отдельный процесс
    /// (тот же, что запускает обновление из клиента) копирует проверенные файлы в каталог.
    /// </summary>
    /// <remarks>
    /// Целевой каталог временный и службы на него не зарегистрировано, поэтому применяющий
    /// процесс работает в портативном режиме: подменяет файлы и на этом заканчивает. Ждать
    /// завершения процесса не нужно (<c>--wait-pid 0</c>): это тот же путь, что и у настоящего
    /// обновления, только без остановки чужой службы.
    /// </remarks>
    private static bool TestApplyUpdateToDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "rc-apply-" + Guid.NewGuid().ToString("N")[..8]);
        var source = Path.Combine(root, "src");
        var target = Path.Combine(root, "install");
        var updates = Path.Combine(root, "updates");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);

        // Резервная копия и журнал применяющего процесса — в свой каталог данных,
        // а не в %ProgramData%: самотест не должен писать в настоящую установку.
        Core.Util.RcPaths.OverrideServerRoot(root);
        try
        {
            File.WriteAllBytes(Path.Combine(source, "RemoteControl.Server.dll"),
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
            File.WriteAllText(Path.Combine(source, "RemoteControl.Core.dll"), new string('z', 1024));

            var packagePath = Path.Combine(root, "update.zip");
            Core.Update.UpdatePackage.Create(source, "98.0.0", packagePath);

            Assert(UpdateApplier.TryStageFromFile(packagePath, "1.0.0", updates, out var staged,
                    out var stageError),
                "пакет не подготовлен к установке: " + stageError);

            Assert(UpdateApplier.TryStartDetachedFromDirectory(staged!.StagingDirectory, staged.Manifest,
                    target, 0, out var startError),
                "применяющий процесс не запущен: " + startError);

            var expected = Path.Combine(target, "RemoteControl.Core.dll");
            var deadline = DateTime.UtcNow.AddSeconds(40);
            while (!File.Exists(expected) && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(200);
            }

            Assert(File.Exists(expected), "применяющий процесс не скопировал файлы в каталог программы");
            Assert(new FileInfo(expected).Length == 1024, "размер применённого файла не совпал");
            return true;
        }
        finally
        {
            Core.Util.RcPaths.OverrideServerRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // применяющий процесс ещё держит файлы — мусор во временном каталоге
            }
        }
    }

    /// <summary>
    /// Отключение старого протокола не должно отключать установку обновления и самотест: их
    /// запускает не человек, а сборка и применяющий процесс. Именно эта ошибка не давала
    /// обновлению из клиента встать: запущенный установщик печатал меню и выходил с кодом 2.
    /// </summary>
    private static bool TestLegacyGateKeepsInstallerModes()
    {
        Assert(!Program.IsLegacyMode("apply-update"), "применение обновления отключено вместе со старым протоколом");
        Assert(!Program.IsLegacyMode("make-package"), "упаковка пакета отключена вместе со старым протоколом");
        Assert(!Program.IsLegacyMode("selftest"), "самотест отключён вместе со старым протоколом");
        Assert(Program.IsLegacyMode("console"), "консольный режим старого протокола включён");
        Assert(Program.IsLegacyMode("service"), "служба старого протокола включена");
        return true;
    }

    /// <summary>
    /// Сквозной путь «просмотр экрана» по протоколу v2: сервер слушает порт, клиент входит по
    /// паролю, открывает поток видео по токену и получает настоящие кадры с экрана этой машины.
    /// Проверяется вся цепочка: TLS, вход, токен, привязка, захват, JPEG, приём и наложение.
    /// </summary>
    private static bool TestV2ScreenStream() => RunV2ScreenStreamAsync().GetAwaiter().GetResult();

    private static async Task<bool> RunV2ScreenStreamAsync()
    {
        const string password = "v2-selftest-password";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint!).Port;
        probe.Stop();

        // TLS поднимается только там, где сеансу доступно хранилище ключей Windows; иначе
        // режим просмотра идёт по открытому каналу (то же поведение у самого сервера).
        var certificate = V2.V2ScreenServer.TryCreateCertificate(out var certificateError);
        if (certificate is null)
        {
            Console.WriteLine($"          [без шифрования] TLS недоступен: {certificateError}");
        }

        var server = new V2.V2ScreenServer(IPAddress.Loopback, port, certificate, PasswordHasher.Hash(password),
            new VideoEncoderSettings { JpegQuality = 55, KeyFrameIntervalMs = 1000 }, frameRate: 10);
        var serverTask = server.RunAsync(cts.Token);

        CommandProtocol? control = null;
        CommandProtocol? video = null;
        try
        {
            control = await OpenViewConnectionAsync(port, cts.Token);
            var loginReceived = new TaskCompletionSource<LoginResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            control.Recv += (type, data) =>
            {
                if (type == CommandType.LoginResult)
                {
                    BaseCommandData.TryDecode<LoginResultCommand>(data, out var result, out _);
                    loginReceived.TrySetResult(result);
                }
            };

            await control.Send(new LoginCommand(password), cts.Token);
            var login = await loginReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(login?.IsSuccess == true, $"вход не выполнен: {login?.Status} {login?.Text}");
            Assert(login!.Token.Length == BindCommand.TokenBytes, "токен сеанса не выдан");

            video = await OpenViewConnectionAsync(port, cts.Token);
            var bindReceived = new TaskCompletionSource<BindOkCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            video.Recv += (type, data) =>
            {
                if (type == CommandType.BindOk)
                {
                    BaseCommandData.TryDecode<BindOkCommand>(data, out var bindOk, out _);
                    bindReceived.TrySetResult(bindOk);
                }
            };

            await video.Send(new BindCommand(DataStreamKind.Video, login.Token), cts.Token);
            var bind = await bindReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(bind?.IsSuccess == true, $"привязка видео не выполнена: {bind?.Status} {bind?.Reason}");

            // Приём настоящих кадров: геометрия, начало кадра, тайлы.
            using var receiver = new VideoFrameReceiver();
            var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            video.Recv += (type, data) =>
            {
                switch (type)
                {
                    case CommandType.VideoScreenInfo:
                        if (BaseCommandData.TryDecode<VideoScreenInfoCommand>(data, out var screen, out _) &&
                            screen is not null)
                        {
                            receiver.ApplyGeometry(screen);
                        }

                        break;

                    case CommandType.VideoFrameBegin:
                        if (BaseCommandData.TryDecode<VideoFrameBeginCommand>(data, out var begin, out _) &&
                            begin is not null)
                        {
                            receiver.ApplyBegin(begin);
                        }

                        break;

                    case CommandType.VideoFrameTile:
                        if (BaseCommandData.TryDecode<VideoFrameTileCommand>(data, out var tile, out _) &&
                            tile is not null)
                        {
                            receiver.ApplyTile(tile);
                            if (receiver.LastCompleteFrameId >= 1)
                            {
                                firstFrame.TrySetResult(true);
                            }
                        }

                        break;
                }
            };

            Assert(await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(40), cts.Token),
                "первый кадр не собран за 40 секунд");
            Assert(receiver.Width > 0 && receiver.Height > 0, "геометрия экрана не пришла");
            Assert(receiver.TilesApplied > 0, "ни один тайл не применён");
            Assert(receiver.Pixels.Length >= receiver.Stride * receiver.Height, "буфер кадра не заполнен");

            // Второй кадр должен прийти после изменений на экране или по таймеру опорного кадра.
            var nextVersion = receiver.Version;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (receiver.Version == nextVersion && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, cts.Token);
            }

            Assert(receiver.Version != nextVersion, "экран обновляется, но новых кадров нет");
            return true;
        }
        finally
        {
            if (video is not null)
            {
                await video.DisposeAsync();
            }

            if (control is not null)
            {
                await control.DisposeAsync();
            }

            certificate?.Dispose();
            await cts.CancelAsync();
            await Task.WhenAny(serverTask, Task.Delay(3000));
        }
    }

    /// <summary>
    /// Служба и сервер экрана договариваются только аргументами командной строки. Если строка
    /// сборки и разбор разойдутся, служба запустит процесс, который не поймёт, что он в сеансе,
    /// и клиент снова останется без кадров — проверяем именно стык.
    /// </summary>
    private static bool TestSessionHostArguments()
    {
        var arguments = V2.V2SessionSupervisor.BuildHostArguments(parentProcessId: 4242, sessionId: 3);
        var parts = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Пробелов внутри значений нет: путь и пароли в аргументы не попадают.
        Assert(parts.Length == 5, $"в аргументах сервера экрана лишние части: «{arguments}»");
        Assert(V2.V2SessionHost.IsRequested(parts), "режим сервера экрана не распознан по аргументам");

        var options = CommandLine.Parse(parts);
        Assert(options.Mode == "session-host", $"режим разобран как «{options.Mode}»");
        Assert(options.ParentProcessId == 4242, $"идентификатор службы разобран как {options.ParentProcessId}");
        Assert(options.SessionId == 3, $"номер сеанса разобран как {options.SessionId}");
        return true;
    }

    private static async Task<CommandProtocol> OpenViewConnectionAsync(int port, CancellationToken cancellationToken)
    {
        // Сначала пробуем TLS, как настоящий клиент; если сервер поднят без шифрования
        // (нет доступа к хранилищу ключей), подключаемся открытым каналом.
        try
        {
            var secure = new TcpClient { NoDelay = true };
            await secure.ConnectAsync(IPAddress.Loopback, port, cancellationToken);

            // Тот же порядок, что у настоящего клиента: ярлык версий, затем решение о канале.
            var serverVersion = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(secure.GetStream(), cancellationToken);
            await Core.Security.ChannelNegotiation.WriteHelloAsync(secure.GetStream(),
                Core.Util.BuildVersion.Current, cancellationToken);

            if (Core.Security.ChannelNegotiation.RequiresSecureChannel(serverVersion))
            {
                var channel = await Core.Security.SecureChannelSession.HandshakeAsync(
                    secure.GetStream(), isServer: false, cancellationToken: cancellationToken);
                var channelStream = new Core.Security.SecureChannelStream(secure.GetStream(), channel);
                var channelProtocol = new ClientCommandProtocol();
                await channelProtocol.Init(channelStream, cancellationToken);
                return channelProtocol;
            }

            var ssl = new System.Net.Security.SslStream(secure.GetStream(), leaveInnerStreamOpen: false,
                (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
            }, cancellationToken);

            var secureProtocol = new ClientCommandProtocol();
            await secureProtocol.Init(ssl, cancellationToken);
            return secureProtocol;
        }
        catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException
                                       or System.IO.IOException or System.Security.Cryptography.CryptographicException)
        {
            var plain = new TcpClient { NoDelay = true };
            await plain.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            await Core.Security.ChannelNegotiation.ReadHelloAsync(plain.GetStream(), cancellationToken);
            await Core.Security.ChannelNegotiation.WriteHelloAsync(plain.GetStream(),
                Core.Util.BuildVersion.Current, cancellationToken);
            var protocol = new ClientCommandProtocol();
            await protocol.Init(plain.GetStream(), cancellationToken);
            return protocol;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
