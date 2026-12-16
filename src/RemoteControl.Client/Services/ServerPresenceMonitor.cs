using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Discovery.V2;
using RemoteControl.Client.Models;

namespace RemoteControl.Client.Services;

/// <summary>
/// Проверяет, отвечают ли ПК из списка подключений: при запуске и далее по расписанию.
/// </summary>
/// <remarks>
/// Запрос — тот же, что и при поиске серверов в сети, только адресованный конкретному ПК:
/// сервер отвечает unicast, а клиент по ответу узнаёт версию сервера и ставит плитке состояние
/// «в сети». Пока идёт опрос — состояние «проверяю», чтобы видно было, что клиент не завис.
/// <para>
/// Опрос идёт параллельно по всем подключениям и никогда не ждёт дольше таймаута одного ответа:
/// один выключенный ПК не должен задерживать остальные.
/// </para>
/// </remarks>
public sealed class ServerPresenceMonitor : IAsyncDisposable
{
    private readonly ClientSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <param name="settings">Настройки клиента: включена ли проверка и как часто.</param>
    public ServerPresenceMonitor(ClientSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>Сколько опросов выполнено — для журнала и проверок.</summary>
    public int Passes { get; private set; }

    /// <summary>Запускает опрос: сразу при старте и далее по расписанию из настроек.</summary>
    public void Start(IReadOnlyCollection<SavedConnection> connections)
    {
        if (_loop is not null || !_settings.PresenceProbeEnabled)
        {
            return;
        }

        _loop = Task.Run(() => RunAsync(connections, _cts.Token), CancellationToken.None);
    }

    private async Task RunAsync(IReadOnlyCollection<SavedConnection> connections, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ProbeAllAsync(connections, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"Проверка ПК в сети: {ex.GetType().Name}: {ex.Message}", nameof(ServerPresenceMonitor));
            }

            // Ноль и меньше — «только при запуске»: расписание не заводим.
            if (_settings.PresenceProbeSeconds <= 0)
            {
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.PresenceProbeSeconds), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Один проход по всем подключениям.</summary>
    private async Task ProbeAllAsync(IReadOnlyCollection<SavedConnection> connections, CancellationToken cancellationToken)
    {
        var targets = connections.ToArray();
        if (targets.Length == 0)
        {
            return;
        }

        foreach (var connection in targets)
        {
            connection.Presence = ServerPresence.Ping;
        }

        var probes = targets.Select(connection => ProbeAsync(connection, cancellationToken)).ToArray();
        await Task.WhenAll(probes).ConfigureAwait(false);
        Passes++;

        // Итог прохода — в журнал: по нему видно, что клиент действительно опрашивает ПК,
        // а не просто рисует состояния.
        var summary = string.Join(", ", targets.Select(connection => connection.Presence switch
        {
            ServerPresence.Online => $"«{connection.Caption}» в сети" +
                                     (string.IsNullOrEmpty(connection.ServerVersionText)
                                         ? string.Empty
                                         : $" ({connection.ServerVersionText})"),
            ServerPresence.Offline => $"«{connection.Caption}» не отвечает",
            _ => $"«{connection.Caption}» {connection.Presence}",
        }));
        Log.Info($"Проверка ПК в сети: {summary}", nameof(ServerPresenceMonitor));
    }

    private async Task ProbeAsync(SavedConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await DiscoveryProbe.ProbeAsync(connection.Host, _settings.DiscoveryPort, null,
                cancellationToken).ConfigureAwait(false);

            if (answer is null)
            {
                connection.Presence = ServerPresence.Offline;
                connection.ServerVersionText = string.Empty;
                return;
            }

            connection.ServerVersionText = answer.Response.ServerVersion;
            connection.Presence = ServerPresence.Online;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug($"Проверка «{connection.Caption}»: {ex.Message}", nameof(ServerPresenceMonitor));
            connection.Presence = ServerPresence.Offline;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await Task.WhenAny(_loop, Task.Delay(2000)).ConfigureAwait(false);
        }

        _cts.Dispose();
    }
}
