using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Server.Service;

/// <summary>
/// Хостинг процесса как службы Windows: StartServiceCtrlDispatcher + RegisterServiceCtrlHandlerEx.
/// Реализовано напрямую через SCM, так как пакет System.ServiceProcess недоступен офлайн.
/// </summary>
internal sealed class RcWindowsService
{
    private readonly string _serviceName;
    private readonly Func<CancellationToken, Task> _runAsync;
    private readonly Action<uint, uint>? _onSessionChange;

    // Делегаты держим в полях — иначе GC освободит их, и нативный вызов упадёт.
    private readonly Scm.ServiceMainCallback _mainCallback;
    private readonly Scm.HandlerExCallback _controlHandler;

    private IntPtr _statusHandle = IntPtr.Zero;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    public RcWindowsService(string serviceName, Func<CancellationToken, Task> runAsync,
        Action<uint, uint>? onSessionChange = null)
    {
        _serviceName = serviceName;
        _runAsync = runAsync;
        _onSessionChange = onSessionChange;
        _mainCallback = ServiceMain;
        _controlHandler = HandleControl;
    }

    /// <summary>Запускает диспетчер службы. Возвращает false, если процесс запущен не SCM.</summary>
    public static bool TryRunAsService(string serviceName, Func<CancellationToken, Task> runAsync,
        Action<uint, uint>? onSessionChange = null)
    {
        var service = new RcWindowsService(serviceName, runAsync, onSessionChange);
        service.RunDispatcher();
        return service._startedByScm;
    }

    private bool _startedByScm;

    private void RunDispatcher()
    {
        var table = new[]
        {
            new Scm.SERVICE_TABLE_ENTRY
            {
                lpServiceName = _serviceName,
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(_mainCallback),
            },
            new Scm.SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = IntPtr.Zero },
        };

        if (Scm.StartServiceCtrlDispatcher(table))
        {
            _startedByScm = true;
            return;
        }

        var error = Scm.LastError;
        _startedByScm = false;
        if (error != 1063) // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT — обычный запуск из консоли
        {
            Log.Error($"StartServiceCtrlDispatcher: код {error}. Возможно, нет прав на управление службой.",
                nameof(RcWindowsService));
        }
    }

    private void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = Scm.RegisterServiceCtrlHandlerEx(_serviceName, _controlHandler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            Log.Fatal($"RegisterServiceCtrlHandlerEx: код {Scm.LastError}", category: nameof(RcWindowsService));
            return;
        }

        var accepted = Scm.SERVICE_ACCEPT_STOP | Scm.SERVICE_ACCEPT_SHUTDOWN | Scm.SERVICE_ACCEPT_SESSIONCHANGE;
        ReportStatus(Scm.SERVICE_START_PENDING, accepted, 0, 20_000);

        _cts = new CancellationTokenSource();

        try
        {
            // Основная работа выполняется в фоне, чтобы SCM сразу получил RUNNING.
            _runTask = Task.Run(() => _runAsync(_cts.Token));
            ReportStatus(Scm.SERVICE_RUNNING, accepted, 0, 0);
            _runTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
        catch (Exception ex)
        {
            Log.Fatal($"Служба завершилась с ошибкой: {ex}", category: nameof(RcWindowsService));
        }
        finally
        {
            ReportStatus(Scm.SERVICE_STOPPED, 0, 0, 0);
            Log.Shutdown();
        }
    }

    private uint HandleControl(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case Scm.SERVICE_CONTROL_STOP:
            case Scm.SERVICE_CONTROL_SHUTDOWN:
                ReportStatus(Scm.SERVICE_STOP_PENDING, 0, 1, 30_000);
                try
                {
                    _cts?.Cancel();
                }
                catch (Exception ex)
                {
                    Log.Warn($"Остановка службы: {ex.Message}", nameof(RcWindowsService));
                }

                try
                {
                    _runTask?.Wait(TimeSpan.FromSeconds(25));
                }
                catch
                {
                    // ignore
                }

                ReportStatus(Scm.SERVICE_STOPPED, 0, 0, 0);
                return 0;

            case Scm.SERVICE_CONTROL_SESSIONCHANGE:
                try
                {
                    _onSessionChange?.Invoke(eventType, 0);
                }
                catch (Exception ex)
                {
                    Log.Debug($"Обработка смены сеанса: {ex.Message}", nameof(RcWindowsService));
                }

                return 0;

            case Scm.SERVICE_CONTROL_INTERROGATE:
                ReportStatus(Scm.SERVICE_RUNNING,
                    Scm.SERVICE_ACCEPT_STOP | Scm.SERVICE_ACCEPT_SHUTDOWN | Scm.SERVICE_ACCEPT_SESSIONCHANGE, 0, 0);
                return 0;

            default:
                return 0;
        }
    }

    private void ReportStatus(uint state, uint accepted, uint checkpoint, uint waitHint)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new Scm.SERVICE_STATUS
        {
            dwServiceType = Scm.SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = accepted,
            dwWin32ExitCode = 0,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = checkpoint,
            dwWaitHint = waitHint,
        };

        Scm.SetServiceStatus(_statusHandle, ref status);
    }
}
