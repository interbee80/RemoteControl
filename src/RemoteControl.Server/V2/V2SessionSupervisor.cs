using System.Diagnostics;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Win32;

namespace RemoteControl.Server.V2;

/// <summary>
/// Следит, чтобы сервер экрана работал в интерактивном сеансе пользователя.
/// </summary>
/// <remarks>
/// Служба живёт в сеансе 0 и рабочего стола пользователя не видит: захват экрана оттуда
/// отвечает «отказано в доступе» (BitBlt, код 5), ввод тоже некуда направлять. Поэтому служба
/// не слушает порт сама, а держит в активном сеансе процесс <see cref="V2SessionHost"/>:
/// <list type="number">
///   <item>находит активный сеанс (консольный или подключённый);</item>
///   <item>запускает в нём себя же с аргументом <c>--session-host</c> от имени SYSTEM
///   (запасной вариант — от имени вошедшего пользователя);</item>
///   <item>перезапускает процесс при падении и при смене активного сеанса;</item>
///   <item>останавливает его, когда интерактивного сеанса нет совсем.</item>
/// </list>
/// </remarks>
public sealed class V2SessionSupervisor : IAsyncDisposable
{
    /// <summary>Как часто проверяется состояние сеанса и процесса.</summary>
    private const int PollIntervalMs = 2000;

    /// <summary>Пауза перед повторным запуском после первой неудачи.</summary>
    private const int RestartDelayMs = 1000;

    /// <summary>Предел затухания между попытками запуска.</summary>
    private const int MaxBackoffMs = 30_000;

    private readonly string _hostExecutable;
    private readonly CancellationTokenSource _cts = new();

    private int _currentProcessId;
    private int _currentSessionId = -1;
    private DateTime _lastStartUtc = DateTime.MinValue;
    private int _startFailures;
    private bool _useSystemToken;

    /// <param name="hostExecutable">Программа сервера экрана; по умолчанию — текущий exe.</param>
    /// <param name="preferSystemToken">
    /// Запускать от SYSTEM: тогда доступен защищённый рабочий стол (UAC, экран входа).
    /// </param>
    public V2SessionSupervisor(string? hostExecutable = null, bool preferSystemToken = true)
    {
        _hostExecutable = hostExecutable ?? Environment.ProcessPath ??
            Path.Combine(AppContext.BaseDirectory, "RemoteControl.Server.exe");
        _useSystemToken = preferSystemToken;
    }

    /// <summary>Номер сеанса, в котором работает сервер экрана, или -1.</summary>
    public int CurrentSessionId => Volatile.Read(ref _currentSessionId);

    /// <summary>Идентификатор процесса сервера экрана или 0.</summary>
    public int CurrentProcessId => Volatile.Read(ref _currentProcessId);

    /// <summary>
    /// Аргументы процесса сервера экрана. Разбираются тем же <see cref="CommandLine"/>,
    /// что и аргументы установки: одна точка правды о том, как называется режим.
    /// </summary>
    public static string BuildHostArguments(int parentProcessId, int sessionId)
        => $"{V2SessionHost.HostArgument} --parent {parentProcessId} --session {sessionId}";

    /// <summary>Держит сервер экрана запущенным до отмены.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);

        while (!linked.IsCancellationRequested)
        {
            try
            {
                EnsureHost();
            }
            catch (Exception ex)
            {
                Log.Warn($"Наблюдение за сервером экрана: {ex.Message}", nameof(V2SessionSupervisor));
            }

            try
            {
                await Task.Delay(PollIntervalMs, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        StopHost();
    }

    /// <summary>Одна проверка: должен ли сервер экрана работать и в каком сеансе.</summary>
    private void EnsureHost()
    {
        var session = SessionHelper.FindTargetSession();
        var alive = IsHostAlive();

        if (session is null)
        {
            if (alive || Volatile.Read(ref _currentSessionId) >= 0)
            {
                Log.Info("Интерактивного сеанса нет — сервер экрана остановлен.", nameof(V2SessionSupervisor));
            }

            StopHost();
            Volatile.Write(ref _currentSessionId, -1);
            return;
        }

        if (alive && Volatile.Read(ref _currentSessionId) == session.SessionId)
        {
            return;
        }

        if (alive)
        {
            Log.Info($"Сменился активный сеанс ({_currentSessionId} → {session.SessionId}) — " +
                     "перезапуск сервера экрана.", nameof(V2SessionSupervisor));
        }
        else if (Volatile.Read(ref _currentProcessId) > 0)
        {
            _startFailures++;
            Log.Warn($"Процесс сервера экрана завершился (PID {CurrentProcessId}) — перезапуск.",
                nameof(V2SessionSupervisor));
        }

        StopHost();

        // Затухание: при повторных неудачах не забиваем журнал и не крутим процессор.
        var backoff = Math.Min(MaxBackoffMs, RestartDelayMs * Math.Max(1, _startFailures + 1));
        if ((DateTime.UtcNow - _lastStartUtc).TotalMilliseconds < backoff)
        {
            return;
        }

        _lastStartUtc = DateTime.UtcNow;

        var arguments = BuildHostArguments(Environment.ProcessId, session.SessionId);
        if (!SessionHelper.TryLaunchInSession(_hostExecutable, arguments, session.SessionId, _useSystemToken,
                out var processId, out var error))
        {
            _startFailures++;
            Log.Error($"Не удалось запустить сервер экрана в сеансе {session.SessionId} " +
                      $"(попытка {_startFailures}): {error}", nameof(V2SessionSupervisor));

            if (_startFailures >= 3 && _useSystemToken)
            {
                // Как и в старой службе: SYSTEM-токен нужен для защищённого рабочего стола,
                // без него захват и ввод работают только в обычном рабочем столе.
                _useSystemToken = false;
                _startFailures = 0;
                Log.Warn("SYSTEM-токен недоступен: сервер экрана будет запускаться от имени " +
                         "вошедшего пользователя. Захват защищённого рабочего стола (UAC, экран входа) " +
                         "в этом режиме недоступен.", nameof(V2SessionSupervisor));
            }

            return;
        }

        _startFailures = 0;
        Interlocked.Exchange(ref _currentProcessId, processId);
        Volatile.Write(ref _currentSessionId, session.SessionId);
        Log.Info($"Сервер экрана запущен в сеансе {session.SessionId}: PID {processId}", nameof(V2SessionSupervisor));
    }

    private bool IsHostAlive()
    {
        var processId = Volatile.Read(ref _currentProcessId);
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            // Процесса уже нет.
            return false;
        }
    }

    private void StopHost()
    {
        var processId = Interlocked.Exchange(ref _currentProcessId, 0);
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            Log.Info($"Процесс сервера экрана {processId} остановлен.", nameof(V2SessionSupervisor));
        }
        catch
        {
            // Процесс уже завершён.
        }
    }

    /// <summary>Останавливает сервер экрана вместе со службой.</summary>
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        StopHost();
        _cts.Dispose();
    }
}
