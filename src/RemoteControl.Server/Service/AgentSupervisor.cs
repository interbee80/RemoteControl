using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;
using RemoteControl.Core.Win32;
using RemoteControl.Server.AgentIpc;

namespace RemoteControl.Server.Service;

/// <summary>
/// Следит за тем, чтобы в интерактивном сеансе всегда работал агент.
/// Служба находится в сеансе 0 и не видит рабочий стол пользователя, поэтому:
///   1. находит активный сеанс (консольный или подключённый);
///   2. запускает в нём RemoteControl.Server.exe --agent от имени SYSTEM
///      (fallback — от имени пользователя);
///   3. ждёт подключения агента к именованному каналу;
///   4. перезапускает агента при падении или смене сеанса.
/// </summary>
public sealed class AgentSupervisor : IAsyncDisposable
{
    private readonly string _agentExecutable;
    private readonly bool _preferSystemToken;
    private readonly int _restartDelayMs;
    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private string? _currentPipeName;
    private int _currentSessionId = -1;
    private int _currentProcessId;
    private DateTime _lastStartUtc = DateTime.MinValue;
    private int _startFailures;
    private bool _useSystemToken;

    public AgentSupervisor(string agentExecutable, bool preferSystemToken, int restartDelayMs)
    {
        _agentExecutable = agentExecutable;
        _preferSystemToken = preferSystemToken;
        _useSystemToken = preferSystemToken;
        _restartDelayMs = Math.Max(500, restartDelayMs);
        Link.Disconnected += () =>
        {
            Log.Warn("Агент отключился — будет перезапущен.", nameof(AgentSupervisor));
            Interlocked.Exchange(ref _currentProcessId, 0);
        };
    }

    public AgentLink Link { get; } = new();

    public int CurrentSessionId => Volatile.Read(ref _currentSessionId);

    public void Start() => _loop ??= Task.Run(() => SupervisorLoopAsync(_cts.Token));

    /// <summary>Немедленная проверка (по уведомлению о смене сеанса).</summary>
    public void Nudge()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // проверка уже запрошена
        }
    }

    private readonly SemaphoreSlim _wake = new(0, 1);

    private async Task SupervisorLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await EnsureAgentAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"Наблюдение за агентом: {ex.Message}", nameof(AgentSupervisor));
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task EnsureAgentAsync(CancellationToken cancellationToken)
    {
        var session = SessionHelper.FindTargetSession();
        if (session is null)
        {
            if (Link.IsConnected)
            {
                Log.Info("Интерактивный сеанс завершён — агент останавливается.", nameof(AgentSupervisor));
                await Link.DisposeAsync().ConfigureAwait(false);
            }

            Volatile.Write(ref _currentSessionId, -1);
            return;
        }

        if (Link.IsConnected)
        {
            var stillAlive = IsAgentAlive();
            if (stillAlive && Link.AgentSessionId == session.SessionId)
            {
                return;
            }

            if (!stillAlive)
            {
                Log.Warn("Процесс агента не найден — перезапуск.", nameof(AgentSupervisor));
                await Link.DisposeAsync().ConfigureAwait(false);
            }
            else if (Link.AgentSessionId != session.SessionId)
            {
                Log.Info($"Сменился активный сеанс ({Link.AgentSessionId} → {session.SessionId}) — перезапуск агента.",
                    nameof(AgentSupervisor));
                await Link.DisposeAsync().ConfigureAwait(false);
                KillAgentProcess();
            }
            else
            {
                return;
            }
        }

        // Затухание: при повторных неудачах не забиваем журнал и не крутим CPU.
        var backoff = Math.Min(30_000, _restartDelayMs * Math.Max(1, _startFailures + 1));
        if ((DateTime.UtcNow - _lastStartUtc).TotalMilliseconds < backoff)
        {
            return;
        }

        _lastStartUtc = DateTime.UtcNow;
        Volatile.Write(ref _currentSessionId, session.SessionId);

        var pipeName = AgentPipe.CreatePipeName();
        _currentPipeName = pipeName;

        var arguments = $"--agent --pipe \"{pipeName}\" --session {session.SessionId} " +
                        $"--parent {Environment.ProcessId} --data-dir \"{RcPaths.ServerRoot}\"";
        if (!SessionHelper.TryLaunchInSession(_agentExecutable, arguments, session.SessionId, _useSystemToken,
                out var processId, out var error))
        {
            _startFailures++;
            Log.Error($"Не удалось запустить агента в сеансе {session.SessionId} (попытка {_startFailures}): {error}",
                nameof(AgentSupervisor));

            if (_startFailures >= 3 && _useSystemToken)
            {
                _useSystemToken = false;
                _startFailures = 0;
                Log.Warn("SYSTEM-токен недоступен: агент будет запускаться от имени вошедшего пользователя. " +
                         "Захват защищённого рабочего стола (UAC, экран входа) в этом режиме недоступен.",
                    nameof(AgentSupervisor));
            }

            return;
        }

        _startFailures = 0;
        Interlocked.Exchange(ref _currentProcessId, processId);
        Log.Info($"Агент запущен в сеансе {session.SessionId}: PID {processId}, канал «{pipeName}».",
            nameof(AgentSupervisor));

        var connected = await Link.WaitForAgentAsync(pipeName, null, TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);

        if (!connected)
        {
            Log.Warn("Агент не подключился к каналу за 15 с — будет новая попытка.", nameof(AgentSupervisor));
            KillAgentProcess();
        }
        else
        {
            Log.Info($"Агент готов: сеанс {Link.AgentSessionId}, {(Link.AgentIsSystem ? "SYSTEM" : Link.AgentUserName)}",
                nameof(AgentSupervisor));
        }
    }

    private bool IsAgentAlive()
    {
        var processId = Volatile.Read(ref _currentProcessId);
        if (processId <= 0)
        {
            // Агент мог быть запущен ранее; проверяем по имени процесса.
            return Link.IsConnected;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void KillAgentProcess()
    {
        var processId = Interlocked.Exchange(ref _currentProcessId, 0);
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            process.Kill();
            Log.Info($"Процесс агента {processId} остановлен.", nameof(AgentSupervisor));
        }
        catch
        {
            // процесс уже завершён
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await Task.WhenAny(_loop, Task.Delay(2000)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        KillAgentProcess();
        await Link.DisposeAsync().ConfigureAwait(false);
        _wake.Dispose();
        _cts.Dispose();
    }
}
