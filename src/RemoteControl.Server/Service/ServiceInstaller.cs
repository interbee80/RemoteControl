using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Server.Service;

/// <summary>
/// Управление жизненным циклом службы через нативный SCM (без NuGet-пакета
/// System.ServiceProcess, который недоступен офлайн).
/// </summary>
internal static class ServiceInstaller
{
    public const string DefaultServiceName = "RemoteControlServer";
    public const string DisplayName = "RemoteControl Server (удалённое управление ПК)";

    private const string Description =
        "Служба удалённого управления компьютером RemoteControl. " +
        "Обслуживает защищённые TLS-подключения администратора, обеспечивает передачу экрана, " +
        "ввод мыши и клавиатуры, звук и управление устройствами. " +
        "Агент захвата запускается в интерактивном сеансе от имени SYSTEM.";

    public static bool IsInstalled(string serviceName = DefaultServiceName)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var service = Scm.OpenService(scm, serviceName, Scm.SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return false;
            }

            Scm.CloseServiceHandle(service);
            return true;
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }

    public static (bool Success, string Message) Install(string binaryPath, string serviceName = DefaultServiceName,
        string? arguments = null)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CREATE_SERVICE | Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return (false, $"OpenSCManager: код {Scm.LastError}. Требуются права администратора.");
        }

        try
        {
            if (IsInstalled(serviceName))
            {
                // Настройки применяем и к уже установленной службе: иначе у тех, кто ставил
                // прошлую версию, остаётся отложенный автозапуск и служба поднимается через
                // две минуты после загрузки — «сервер не отвечает сразу после ребута».
                var existing = Scm.OpenService(scm, serviceName, Scm.SERVICE_ALL_ACCESS);
                if (existing == IntPtr.Zero)
                {
                    return (true, $"Служба «{serviceName}» уже установлена (OpenService: код {Scm.LastError}).");
                }

                try
                {
                    ApplySettings(existing);
                }
                finally
                {
                    Scm.CloseServiceHandle(existing);
                }

                return (true, $"Служба «{serviceName}» уже установлена, настройки обновлены.");
            }

            var service = Scm.CreateService(
                scm,
                serviceName,
                DisplayName,
                Scm.SERVICE_ALL_ACCESS,
                Scm.SERVICE_WIN32_OWN_PROCESS,
                Scm.SERVICE_AUTO_START,
                Scm.SERVICE_ERROR_NORMAL,
                arguments is null ? $"\"{binaryPath}\"" : $"\"{binaryPath}\" {arguments}",
                null,
                IntPtr.Zero,
                null,
                null, // LocalSystem — служба должна работать от имени системы
                null);

            if (service == IntPtr.Zero)
            {
                var error = Scm.LastError;
                if (error == Scm.ERROR_SERVICE_EXISTS)
                {
                    return (true, $"Служба «{serviceName}» уже установлена.");
                }

                return (false, $"CreateService: код {error}.");
            }

            try
            {
                ApplySettings(service);
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }

            Log.Info($"Служба «{serviceName}» установлена: {binaryPath}", nameof(ServiceInstaller));
            return (true, $"Служба «{serviceName}» установлена и настроена на автозапуск от имени SYSTEM.");
        }
        catch (Exception ex)
        {
            return (false, $"Установка службы: {ex.Message}");
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }

    /// <summary>Перезапуск при сбое: 5 с, 30 с, 120 с; счётчик сбрасывается раз в сутки.</summary>
    private static void ConfigureFailureActions(IntPtr service)
    {
        var actions = new[]
        {
            new Scm.SC_ACTION { Type = Scm.SC_ACTION_RESTART, Delay = 5000 },
            new Scm.SC_ACTION { Type = Scm.SC_ACTION_RESTART, Delay = 30_000 },
            new Scm.SC_ACTION { Type = Scm.SC_ACTION_RESTART, Delay = 120_000 },
        };

        var handle = GCHandle.Alloc(actions, GCHandleType.Pinned);
        try
        {
            var failure = new Scm.SERVICE_FAILURE_ACTIONS
            {
                dwResetPeriod = 86400,
                lpRebootMsg = null,
                lpCommand = null,
                cActions = (uint)actions.Length,
                lpsaActions = handle.AddrOfPinnedObject(),
            };
            Scm.ChangeServiceConfig2(service, Scm.SERVICE_CONFIG_FAILURE_ACTIONS, ref failure);
        }
        catch (Exception ex)
        {
            Log.Debug($"Настройка действий при сбое: {ex.Message}", nameof(ServiceInstaller));
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Применяет настройки службы: описание, реакция на падения и **обычный автозапуск**.
    /// </summary>
    /// <remarks>
    /// Раньше здесь ставился отложенный автозапуск (`fDelayedAutostart = true`): Windows поднимает
    /// такую службу примерно через две минуты после загрузки, и сразу после перезагрузки сервер не
    /// отвечал на подключение — выглядело как «служба не поднимается». Для удалённого доступа
    /// доступность сразу после загрузки важнее нескольких секунд времени загрузки.
    /// </remarks>
    private static void ApplySettings(IntPtr service)
    {
        var description = new Scm.SERVICE_DESCRIPTION { lpDescription = Description };
        Scm.ChangeServiceConfig2(service, Scm.SERVICE_CONFIG_DESCRIPTION, ref description);

        ConfigureFailureActions(service);

        Scm.ChangeServiceConfig(service, Scm.SERVICE_NO_CHANGE, Scm.SERVICE_AUTO_START,
            Scm.SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);

        var delayed = new Scm.SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = false };
        Scm.ChangeServiceConfig2(service, Scm.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, ref delayed);
    }

    public static (bool Success, string Message) Uninstall(string serviceName = DefaultServiceName)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return (false, $"OpenSCManager: код {Scm.LastError}. Требуются права администратора.");
        }

        try
        {
            var service = Scm.OpenService(scm, serviceName, Scm.SERVICE_STOP | Scm.SERVICE_QUERY_STATUS |
                                                         Scm.SERVICE_CHANGE_CONFIG | 0x00010000 /* DELETE */);
            if (service == IntPtr.Zero)
            {
                var error = Scm.LastError;
                if (error == Scm.ERROR_SERVICE_DOES_NOT_EXIST)
                {
                    return (true, $"Служба «{serviceName}» не найдена.");
                }

                return (false, $"OpenService: код {error}.");
            }

            try
            {
                Stop(service);
                if (!Scm.DeleteService(service))
                {
                    return (false, $"DeleteService: код {Scm.LastError}.");
                }

                Log.Info($"Служба «{serviceName}» удалена.", nameof(ServiceInstaller));
                return (true, $"Служба «{serviceName}» остановлена и удалена.");
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }

    public static (bool Success, string Message) Start(string serviceName = DefaultServiceName)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return (false, $"OpenSCManager: код {Scm.LastError}.");
        }

        try
        {
            var service = Scm.OpenService(scm, serviceName, Scm.SERVICE_START | Scm.SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return (false, $"OpenService: код {Scm.LastError}.");
            }

            try
            {
                if (!Scm.StartService(service, 0, null))
                {
                    var error = Scm.LastError;
                    if (error == Scm.ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        return (true, "Служба уже запущена.");
                    }

                    return (false, $"StartService: код {error}.");
                }

                return (true, "Служба запущена.");
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Запустить службу и дождаться состояния «работает».
    /// Если служба сразу останавливается, это почти всегда блокировка средствами защиты:
    /// сообщение об этом содержит подсказку, где искать инструкцию по исключениям.
    /// </summary>
    public static (bool Success, string Message) StartAndWait(string serviceName = DefaultServiceName,
        int timeoutSeconds = 25)
    {
        var (started, message) = Start(serviceName);
        if (!started)
        {
            return (false, message);
        }

        var attempts = Math.Max(4, timeoutSeconds * 2);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            Thread.Sleep(500);
            var (installed, state) = GetStatus(serviceName);
            if (!installed)
            {
                return (false, "Служба исчезла из диспетчера служб.");
            }

            if (state == Scm.SERVICE_RUNNING)
            {
                return (true, "Служба запущена и работает.");
            }

            if (state == Scm.SERVICE_STOPPED && attempt >= 2)
            {
                return (false,
                    "Служба остановилась сразу после запуска. Чаще всего это блокировка средствами " +
                    "защиты (антивирус/EDR): процессу не дали создать службу или запуститься. " +
                    "Проверьте журнал установки и добавьте программу в исключения — " +
                    "инструкция в файле ANTIVIRUS-EXCLUSIONS.txt в каталоге данных.");
            }
        }

        var (_, lastState) = GetStatus(serviceName);
        return (false, $"Служба не перешла в состояние «работает» за {timeoutSeconds} с " +
                       $"(текущее состояние: {DescribeState(lastState)}).");
    }

    /// <summary>
    /// Признак блокировки средством защиты: процесс принудительно завершён
    /// (0x40000015 — STATUS_FATAL_APP_EXIT).
    /// </summary>
    public const int StatusFatalAppExit = unchecked((int)0x40000015);

    public const string AntivirusBlockedMessage =
        "Процесс, работавший со службой, был принудительно завершён (код 0x40000015). " +
        "Это характерный признак блокировки средством защиты (Kaspersky и подобные): " +
        "создание и запуск службы от SYSTEM они расценивают как опасное действие. " +
        "Добавьте RemoteControl.Server.exe в «доверенные приложения» с отключением контроля " +
        "активности — инструкция в ANTIVIRUS-EXCLUSIONS.txt в каталоге данных.";

    /// <summary>
    /// Запуск службы через отдельный процесс.
    ///
    /// Зачем: средство защиты завершает именно тот процесс, который вызывает StartService.
    /// Если делать это в дочернем процессе, установщик выживет, получит код завершения
    /// и сможет внятно объяснить причину вместо молчаливого обрыва.
    /// </summary>
    public static (bool Success, string Message) StartViaChildProcess(int timeoutSeconds = 45)
    {
        var (fileName, arguments) = RemoteControl.Server.Install.Elevation.BuildCommandLine(["--internal-start"]);

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false, // вывод дочернего процесса идёт прямо в нашу консоль
                WorkingDirectory = AppContext.BaseDirectory,
            };

            using var child = System.Diagnostics.Process.Start(startInfo);
            if (child is null)
            {
                return StartAndWait();
            }

            if (!child.WaitForExit(timeoutSeconds * 1000))
            {
                try
                {
                    child.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignore
                }

                return (false, $"Процесс запуска службы не завершился за {timeoutSeconds} с.");
            }

            return child.ExitCode switch
            {
                0 => (true, "Служба запущена и работает."),
                8 => (false, "Служба зарегистрирована, но не запустилась — причина указана выше."),
                StatusFatalAppExit => (false, AntivirusBlockedMessage),
                _ => unchecked((uint)child.ExitCode) >= 0x80000000u
                    ? (false, $"{AntivirusBlockedMessage} (код 0x{unchecked((uint)child.ExitCode):X8})")
                    : (false, $"Процесс запуска службы завершился с кодом {child.ExitCode}."),
            };
        }
        catch (Exception ex)
        {
            Log.Debug($"Запуск службы дочерним процессом не удался ({ex.Message}), выполняю в текущем.",
                nameof(ServiceInstaller));
            return StartAndWait();
        }
    }

    /// <summary>
    /// Остановка и удаление службы через отдельный процесс — по той же причине,
    /// что и <see cref="StartViaChildProcess"/>.
    /// </summary>
    public static (bool Success, string Message) UninstallViaChildProcess(int timeoutSeconds = 60)
    {
        var (fileName, arguments) = RemoteControl.Server.Install.Elevation.BuildCommandLine(["--internal-remove-service"]);

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };

            using var child = System.Diagnostics.Process.Start(startInfo);
            if (child is null)
            {
                return Uninstall();
            }

            if (!child.WaitForExit(timeoutSeconds * 1000))
            {
                try
                {
                    child.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignore
                }

                return (false, $"Процесс удаления службы не завершился за {timeoutSeconds} с.");
            }

            return child.ExitCode switch
            {
                0 => (true, "Служба остановлена и удалена."),
                StatusFatalAppExit => (false, AntivirusBlockedMessage),
                _ => (false, $"Процесс удаления службы завершился с кодом {child.ExitCode}."),
            };
        }
        catch (Exception ex)
        {
            Log.Debug($"Удаление службы дочерним процессом не удалось ({ex.Message}), выполняю в текущем.",
                nameof(ServiceInstaller));
            return Uninstall();
        }
    }

    public static (bool Success, string Message) StopService(string serviceName = DefaultServiceName)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return (false, $"OpenSCManager: код {Scm.LastError}.");
        }

        try
        {
            var service = Scm.OpenService(scm, serviceName, Scm.SERVICE_STOP | Scm.SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return (false, $"OpenService: код {Scm.LastError}.");
            }

            try
            {
                Stop(service);
                return (true, "Служба остановлена.");
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }

    private static void Stop(IntPtr service)
    {
        var status = new Scm.SERVICE_STATUS();
        Scm.ControlService(service, Scm.SERVICE_CONTROL_STOP, ref status);

        for (var i = 0; i < 60; i++)
        {
            if (!QueryState(service, out var state) || state == Scm.SERVICE_STOPPED)
            {
                return;
            }

            Thread.Sleep(500);
        }
    }

    public static bool QueryState(IntPtr service, out uint state)
    {
        state = 0;
        var size = Marshal.SizeOf<Scm.SERVICE_STATUS_PROCESS>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Scm.QueryServiceStatusEx(service, 0, buffer, (uint)size, out _))
            {
                return false;
            }

            var status = Marshal.PtrToStructure<Scm.SERVICE_STATUS_PROCESS>(buffer);
            state = status.dwCurrentState;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static string DescribeState(uint state) => state switch
    {
        Scm.SERVICE_STOPPED => "остановлена",
        Scm.SERVICE_START_PENDING => "запускается",
        Scm.SERVICE_STOP_PENDING => "останавливается",
        Scm.SERVICE_RUNNING => "работает",
        _ => $"состояние 0x{state:X}",
    };

    public static (bool Installed, uint State) GetStatus(string serviceName = DefaultServiceName)
    {
        var scm = Scm.OpenSCManager(null, null, Scm.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return (false, 0);
        }

        try
        {
            var service = Scm.OpenService(scm, serviceName, Scm.SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return (false, 0);
            }

            try
            {
                return QueryState(service, out var state) ? (true, state) : (true, 0);
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(scm);
        }
    }
}
