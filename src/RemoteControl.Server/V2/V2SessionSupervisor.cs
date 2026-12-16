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

    /// <summary>
    /// Сколько ждём возвращения сеанса, прежде чем остановить сервер экрана. Выход пользователя
    /// убирает сеанс на мгновение — убивать из-за этого сервер нельзя.
    /// </summary>
    private static readonly TimeSpan SessionGapTolerance = TimeSpan.FromSeconds(20);

    /// <summary>Сколько терпим «процесс есть, порт молчит», прежде чем перезапустить.</summary>
    private static readonly TimeSpan PortSilenceTolerance = TimeSpan.FromSeconds(10);

    private readonly string _hostExecutable;
    private readonly CancellationTokenSource _cts = new();

    private int _currentProcessId;
    private int _currentSessionId = -1;
    private DateTime _lastStartUtc = DateTime.MinValue;
    private int _startFailures;
    private bool _useSystemToken;

    /// <summary>Когда сеанс пропал; null — сеанс на месте.</summary>
    private DateTime? _sessionMissingSinceUtc;
    private bool _waitingLogged;

    /// <param name="hostExecutable">Программа сервера экрана; по умолчанию — текущий exe.</param>
    /// <param name="preferSystemToken">
    /// Запускать от SYSTEM: тогда доступен защищённый рабочий стол (UAC, экран входа).
    /// </param>
    /// <param name="hostExecutable">Программа сервера экрана; по умолчанию — текущий exe.</param>
    /// <param name="preferSystemToken">Запускать от SYSTEM: доступен защищённый рабочий стол.</param>
    /// <param name="port">
    /// Порт, который должен слушать сервер экрана. По нему проверяется не только «процесс жив»,
    /// но и «он действительно принимает подключения»: после обновления или при занятом порте
    /// процесс может жить, ничего не слушая, и тогда клиент видит мёртвый сервер.
    /// </param>
    public V2SessionSupervisor(string? hostExecutable = null, bool preferSystemToken = true, int port = 0)
    {
        _hostExecutable = hostExecutable ?? Environment.ProcessPath ??
            Path.Combine(AppContext.BaseDirectory, "RemoteControl.Server.exe");
        _useSystemToken = preferSystemToken;
        _port = port;
    }

    /// <summary>Проверка, что сервер экрана реально слушает порт.</summary>
    private readonly int _port;

    /// <summary>Когда заметили, что процесс жив, а порт не слушается.</summary>
    private DateTime? _portSilentSinceUtc;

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
            // Выход пользователя — это короткий провал: сеанс на мгновение «не находится», а
            // затем возвращается на экран входа. Раньше именно здесь сервер экрана убивался, и у
            // клиента картинка замирала с разрывом связи. Даём сеансу вернуться.
            _sessionMissingSinceUtc ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _sessionMissingSinceUtc.Value < SessionGapTolerance)
            {
                if (!_waitingLogged)
                {
                    _waitingLogged = true;
                    Log.Info($"Сеанс недоступен (выход пользователя?) — жду до " +
                             $"{SessionGapTolerance.TotalSeconds:F0} с, сервер экрана не останавливаю.",
                        nameof(V2SessionSupervisor));
                }

                return;
            }

            if (alive || Volatile.Read(ref _currentSessionId) >= 0)
            {
                Log.Info("Интерактивного сеанса нет — сервер экрана остановлен.", nameof(V2SessionSupervisor));
            }

            StopHost();
            Volatile.Write(ref _currentSessionId, -1);
            return;
        }

        _sessionMissingSinceUtc = null;
        _waitingLogged = false;

        if (alive && Volatile.Read(ref _currentSessionId) == session.SessionId)
        {
            // Процесс жив, но порт может не слушаться: например, после обновления остался старый
            // сервер экрана или порт занят. Раньше это выглядело как «служба работает, а сервер
            // мёртв» — и не лечилось само. Теперь такой процесс перезапускается.
            if (_port > 0 && !IsPortListening())
            {
                _portSilentSinceUtc ??= DateTime.UtcNow;
                if (DateTime.UtcNow - _portSilentSinceUtc.Value > PortSilenceTolerance)
                {
                    Log.Warn($"Сервер экрана жив, но порт {_port} не слушается " +
                             $"{PortSilenceTolerance.TotalSeconds:F0} с — перезапускаю.", nameof(V2SessionSupervisor));
                    StopHost();
                    _portSilentSinceUtc = null;
                }
            }
            else
            {
                _portSilentSinceUtc = null;
            }

            return;
        }

        _portSilentSinceUtc = null;

        if (alive)
        {
            Log.Info($"Сменился активный сеанс ({_currentSessionId} → {session.SessionId}) — " +
                     "перезапуск сервера экрана.", nameof(V2SessionSupervisor));
        }
        else if (Volatile.Read(ref _currentProcessId) > 0)
        {
            _startFailures++;
            var exit = DescribeExit(CurrentProcessId);
            Log.Warn($"Процесс сервера экрана завершился (PID {CurrentProcessId}{exit}) — перезапуск.",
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

    /// <summary>Слушает ли кто-нибудь порт сервера (проверка подключением, а не процессом).</summary>
    private bool IsPortListening()
    {
        // Проверяем занятость порта попыткой привязаться, а НЕ подключением: подключение
        // открывало TCP-сессию к нашему же TLS-серверу и обрывало её на рукопожатии — сервер
        // писал «Received an unexpected EOF» каждые две секунды, а журнал забивался мусором.
        try
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, _port);
            probe.Start();
            probe.Stop();

            // Привязались — значит порт свободен, никто не слушает.
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            // Занят — сервер слушает (наш или чужой, но порт в работе).
            return true;
        }
    }

    /// <summary>Код завершения процесса — по нему видно, упал он или его закрыла система.</summary>
    private static string DescribeExit(int processId)
    {
        if (processId <= 0)
        {
            return string.Empty;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return $", завершён: {process.HasExited}, код {process.ExitCode}";
        }
        catch (Exception ex)
        {
            return $", подробности недоступны: {ex.GetType().Name}";
        }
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
